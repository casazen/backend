using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Octorate.Services;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Octorate;

public sealed record PreparationSelection(Guid OrgId, Guid PropertyId);
public sealed record PreparationCandidate(Guid OrgId, Guid PropertyId, string OrganizationName, string PropertyName, IReadOnlyList<string> MissingFields);
public sealed record PreparationCandidates(IReadOnlyList<PreparationCandidate> Items, bool HasMore);
public sealed record PreparationRow(Guid Id, Guid BatchId, Guid OrgId, Guid PropertyId, string PropertyName, string? OrganizationName,
    string Status, string? AccommodationId, string? SupplierReference, string? ErrorCode, DateTime UpdatedAt,
    DateTime? LastCheckedAt, OctoratePreparationOperation? LastFailedOperation, int? LastUpstreamStatusCode, bool CanAuthorizeManagedConsent,
    DateTime? AccommodationVerifiedAt, string? VerifiedLicenseTier, int? VerifiedRoomsLimit, DateOnly? VerifiedLicenseExpiry,
    int? InventoryRoomCount, string? LicenseBlockReason, string? LicenseApiPermission);
public sealed record PreparationBatch(Guid Id, IReadOnlyList<PreparationRow> Rows);
public sealed record HostPreparationRow(Guid PropertyId, string PropertyName, OctoratePreparationStatus Status,
    string? Reason, DateTime? LastCheckedAt, DateTime UpdatedAt, DateTime? AccommodationVerifiedAt, string? VerifiedLicenseTier,
    int? VerifiedRoomsLimit, DateOnly? VerifiedLicenseExpiry, int? InventoryRoomCount, string? LicenseBlockReason);

public sealed partial class OctoratePreparationService(
    AppDbContext db,
    IOctorateApiClient client,
    IOctorateOrgScope scope,
    OctoratePropertyCreator creator,
    IOptions<OctorateOptions> options,
    IHostEnvironment host,
    TimeProvider clock,
    IServiceScopeFactory? staffScopes = null,
    ILogger<OctoratePreparationService>? logger = null,
    IBackgroundJobClient? jobs = null)
{
    public const string VerificationJobId = "octorate-preparation-verify";
    public const string VerificationCron = "*/15 * * * *";
    private const string Tenant = AppDbContext.TenantQueryFilter;
    private const string LegacyCreationPreconditionFailed = "octorate_network_unknown";
    private const string CreationPreconditionFailed = "octorate_preparation_create_precondition_failed";
    private const string EnvironmentCheckFailed = "octorate_preparation_environment_mismatch";
    private const string MasterCheckFailed = "octorate_preparation_master_check_failed";
    private const string NetworkAccessDisabled = "octorate_preparation_network_access_disabled";
    private const string NetworkMismatch = "octorate_preparation_network_mismatch";
    private const string LicenseInactive = "octorate_preparation_license_inactive";
    private const string LicenseUnconfirmed = "octorate_preparation_license_unconfirmed";
    private const string RateLimited = "octorate_rate_limited";
    private readonly OctorateEnvironment _environment = OctorateEnvironments.Of(host);
    private OctorateEnvironment ExpectedApiEnvironment =>
        OctorateEnvironments.ExpectedApiEnvironment(_environment, options.Value.AllowProductionApiInTest);
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private IQueryable<OctoratePreparation> Rows => db.OctoratePreparations.IgnoreQueryFilters([Tenant])
        .Where(r => r.Environment == _environment);
    private IQueryable<Property> PublishedShortRentProperties => db.Properties.IgnoreQueryFilters([Tenant]).AsNoTracking()
        .Where(p => p.RentalMode == RentalMode.Short && p.IsActive && p.PublishedOnSite);
    private IQueryable<OctorateListingMapping> ConfirmedMappings =>
        from mapping in db.OctorateListingMappings.IgnoreQueryFilters([Tenant])
        join connection in db.OctorateConnections.IgnoreQueryFilters([Tenant]) on mapping.ConnectionId equals connection.Id
        where connection.Environment == _environment && mapping.Status == OctorateMappingStatus.Confirmed
        select mapping;

    public async Task<PreparationCandidates> CandidatesAsync(string? search, CancellationToken ct)
    {
        const int limit = 300;
        var masterId = options.Value.MasterOrganizationId;
        var term = search?.Trim().ToLowerInvariant();
        var candidates = from property in PublishedShortRentProperties
                         join org in db.Orgs.AsNoTracking() on property.OrgId equals org.Id
                         where property.OrgId != masterId
                             && !Rows.Any(row => row.OrgId == property.OrgId && row.PropertyId == property.Id)
                             && !ConfirmedMappings.Any(mapping => mapping.OrgId == property.OrgId && mapping.PropertyId == property.Id)
                         select new { Property = property, OrganizationName = org.Name, org.ContactEmail, org.ContactPhone };
        if (Guid.TryParse(term, out var propertyId))
            candidates = candidates.Where(row => row.Property.Id == propertyId);
        else if (!string.IsNullOrEmpty(term))
            candidates = candidates.Where(row => row.Property.Name.ToLower().Contains(term) || row.OrganizationName.ToLower().Contains(term));

        var rows = await candidates.OrderBy(row => row.OrganizationName).ThenBy(row => row.Property.Name).ThenBy(row => row.Property.Id)
            .Take(limit + 1)
            .Select(row => new
            {
                Property = new Property
                {
                    Id = row.Property.Id,
                    OrgId = row.Property.OrgId,
                    Name = row.Property.Name,
                    Address = row.Property.Address,
                    City = row.Property.City,
                    PostalCode = row.Property.PostalCode,
                    Country = row.Property.Country,
                    Latitude = row.Property.Latitude,
                    Longitude = row.Property.Longitude,
                },
                row.OrganizationName,
                row.ContactEmail,
                row.ContactPhone,
            }).ToListAsync(ct);
        return new PreparationCandidates(rows.Take(limit).Select(row => new PreparationCandidate(row.Property.OrgId, row.Property.Id,
            row.OrganizationName, row.Property.Name, OctoratePropertyCreator.PropertyErrors(row.Property, row.ContactEmail, row.ContactPhone)
                .Select(error => error.Field).ToArray())).ToArray(), rows.Count > limit);
    }

    public async Task<PreparationBatch> StartAsync(IReadOnlyList<PreparationSelection> selection, CancellationToken ct)
    {
        var (masterId, _) = Settings();
        if (selection.Count is < 1 or > 300 || selection.Any(s => s is null || s.OrgId == masterId)
            || selection.Select(s => s.PropertyId).Distinct().Count() != selection.Count)
            throw Invalid("octorate_preparation_selection");

        if (!await db.OctorateConnections.IgnoreQueryFilters([Tenant]).AnyAsync(c => c.OrgId == masterId && c.Environment == _environment
            && c.Status == OctorateConnectionStatus.Connected && !c.UsesMasterAccount, ct))
            throw Invalid("octorate_master_not_connected");

        var propertyIds = selection.Select(s => s.PropertyId).ToArray();
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.PropertyPreparation, $"batch:{_environment}"));
        var properties = await PublishedShortRentProperties.Where(p => propertyIds.Contains(p.Id)).ToListAsync(ct);
        if (selection.Any(s => !properties.Any(p => p.Id == s.PropertyId && p.OrgId == s.OrgId)))
            throw Invalid("octorate_preparation_selection");

        var existing = await Rows.Where(r => propertyIds.Contains(r.PropertyId)).ToListAsync(ct);
        if (existing.Count > 0)
        {
            if (existing.Count == selection.Count && existing.Select(r => r.BatchId).Distinct().Count() == 1)
                return await ViewAsync(existing[0].BatchId, ct);
            throw Invalid("octorate_preparation_already_exists");
        }

        var batchId = Guid.NewGuid();
        foreach (var item in selection)
            db.OctoratePreparations.Add(new OctoratePreparation
            {
                BatchId = batchId,
                Environment = _environment,
                OrgId = item.OrgId,
                PropertyId = item.PropertyId,
                UpdatedAt = Now,
            });
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return await ViewAsync(batchId, ct);
    }

    public async Task<IReadOnlyList<PreparationRow>> RecentAsync(CancellationToken ct)
    {
        var rows = await Rows.AsNoTracking().OrderByDescending(r => r.UpdatedAt).Take(300).ToListAsync(ct);
        return await DisplayAsync(rows, ct);
    }

    public async Task<PreparationBatch> ViewAsync(Guid batchId, CancellationToken ct)
    {
        var rows = await Rows.AsNoTracking().Where(r => r.BatchId == batchId).OrderBy(r => r.PropertyId).ToListAsync(ct);
        if (rows.Count == 0)
            throw new NotFoundException("Preparation batch not found.") { Code = "octorate_preparation_not_found" };
        return new PreparationBatch(batchId, await DisplayAsync(rows, ct));
    }

    public async Task<IReadOnlyList<HostPreparationRow>> ForHostAsync(HostScope hostScope, CancellationToken ct)
    {
        var properties = db.Properties.AsNoTracking().Where(p => p.OrgId == hostScope.OrgId && p.IsActive).InScope(hostScope);
        return await (
            from row in db.OctoratePreparations.AsNoTracking()
            join property in properties on row.PropertyId equals property.Id
            where row.OrgId == hostScope.OrgId && row.Environment == _environment
            orderby property.Name, property.Id
            select new HostPreparationRow(property.Id, property.Name, row.Status,
                HostReason(row.Status, row.ErrorCode, row.LastFailedOperation), row.LastCheckedAt, row.UpdatedAt,
                row.AccommodationVerifiedAt, row.VerifiedLicenseTier, row.VerifiedRoomsLimit, row.VerifiedLicenseExpiry,
                row.InventoryRoomCount, ObservedLicenseBlock(row.ErrorCode, row.AccommodationVerifiedAt, row.VerifiedLicenseTier,
                    row.VerifiedLicenseExpiry)))
            .ToListAsync(ct);
    }

    public static string? HostReason(OctoratePreparationStatus status, string? errorCode,
        OctoratePreparationOperation? operation = null) =>
        status == OctoratePreparationStatus.Ready ? null : ChannelManagerAuthCodes.Normalize(errorCode) switch
        {
            OctorateAuthException.RefusedCode => "AccessRefused",
            NetworkAccessDisabled or NetworkMismatch => "AccessUnconfirmed",
            "octorate_not_found" when operation == OctoratePreparationOperation.ReadAccommodation => "AccessUnconfirmed",
            "octorate_not_found" or OctorateRequestRejectedException.RejectedCode when
                operation is OctoratePreparationOperation.ReadRooms or OctoratePreparationOperation.CreateRoom => "ProductNeedsReview",
            LicenseInactive => "LicensePending",
            LicenseUnconfirmed => "LicenseUnconfirmed",
            "octorate_preparation_product_pending" => "ProductPending",
            "octorate_preparation_product_required" => "ProductNeedsReview",
            "octorate_preparation_license_pending" or "octorate_unavailable" or "octorate_wrong_environment" or RateLimited
                or EnvironmentCheckFailed or MasterCheckFailed => "VerificationUnavailable",
            null => null,
            _ => "StaffReview",
        };

    private async Task<IReadOnlyList<PreparationRow>> DisplayAsync(List<OctoratePreparation> rows, CancellationToken ct)
    {
        var ids = rows.Select(r => r.Id).ToArray();
        var masterId = options.Value.MasterOrganizationId.GetValueOrDefault();
        var connections = db.OctorateConnections.IgnoreQueryFilters([Tenant]).Where(c => c.Environment == _environment);
        var details = await (
            from row in Rows.AsNoTracking()
            where ids.Contains(row.Id)
            join p in db.Properties.IgnoreQueryFilters([Tenant]) on new { row.OrgId, row.PropertyId } equals new { p.OrgId, PropertyId = p.Id }
            select new
            {
                row.Id,
                PropertyName = p.Name,
                OrganizationName = db.Orgs.Where(org => org.Id == row.OrgId).Select(org => org.Name).FirstOrDefault(),
                CanAuthorize = masterId != Guid.Empty && row.OrgId != Guid.Empty && row.OrgId != masterId && row.AccommodationId != null
                    && !connections.Any(c => c.OrgId == row.OrgId && !c.UsesMasterAccount)
                    && ((row.Status != OctoratePreparationStatus.Ready && p.IsActive && p.RentalMode == RentalMode.Short)
                        || ConfirmedMappings.Any(m => m.OrgId == row.OrgId && m.PropertyId == p.Id && m.OctorateAccommodationId == row.AccommodationId
                            && connections.Any(c => c.Id == m.ConnectionId && c.OrgId == row.OrgId && c.UsesMasterAccount))),
            }).ToDictionaryAsync(r => r.Id, ct);
        return rows.Select(r =>
        {
            var detail = details.GetValueOrDefault(r.Id);
            return new PreparationRow(r.Id, r.BatchId, r.OrgId, r.PropertyId, detail?.PropertyName ?? string.Empty, detail?.OrganizationName,
                r.Status.ToString(), r.AccommodationId, r.SupplierReference, r.ErrorCode, r.UpdatedAt,
                r.LastCheckedAt, r.LastFailedOperation, r.LastUpstreamStatusCode, detail?.CanAuthorize == true,
                r.AccommodationVerifiedAt, r.VerifiedLicenseTier, r.VerifiedRoomsLimit, r.VerifiedLicenseExpiry, r.InventoryRoomCount,
                ObservedLicenseBlock(r.ErrorCode, r.AccommodationVerifiedAt, r.VerifiedLicenseTier, r.VerifiedLicenseExpiry),
                r.LicenseApiPermission);
        }).ToArray();
    }

    public async Task RecordSupplierReferenceAsync(Guid batchId, string reference, CancellationToken ct)
    {
        reference = reference.Trim();
        if (reference.Length is < 1 or > 120)
            throw Invalid("octorate_preparation_reference");
        await using var operation = await LockAsync(batchId, ct);
        var rows = await Rows.Where(r => r.BatchId == batchId).ToListAsync(ct);
        if (rows.Count == 0 || rows.Any(r => r.AccommodationId is null))
            throw Invalid("octorate_preparation_reference");
        foreach (var row in rows)
            row.SupplierReference = reference;
        await db.SaveChangesAsync(ct);
    }

    public async Task ReconcileAsync(Guid batchId, Guid rowId, string accommodationId, CancellationToken ct)
    {
        await using var operation = await LockAsync(batchId, ct);
        var (masterId, billingNetwork) = Settings();
        var row = await Rows.SingleOrDefaultAsync(r => r.BatchId == batchId && r.Id == rowId, ct) ?? throw MissingRow();
        if (row.AccommodationId == accommodationId)
            return;
        if (!CanChooseStructure(row))
            throw Invalid("octorate_preparation_reconcile");
        var property = await ReadPropertyAsync(row, ct);
        var external = await ReadForStaffAsync(masterId, null, async channel =>
        {
            OctorateEnvironments.EnsureMatches(ExpectedApiEnvironment, await channel.GetConfigurationAsync(ct));
            return await channel.GetPropertyAsync(accommodationId, ct);
        });
        if (external.Id != accommodationId || !Matches(property, external) || external.NetworkAccessEnabled == false
            || (external.BillingNetworkName is { } network && network != billingNetwork))
            throw Invalid("octorate_preparation_reconcile");
        await using var assignment = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.PropertyPreparation, $"assignment-org:{_environment}:{row.OrgId:N}"),
            (PostgresAdvisoryLocks.Scope.PropertyPreparation, $"assignment-acc:{_environment}:{accommodationId}"));
        if (await IsLinkedAsync(row, ct) || await IsAssignedAsync(accommodationId, ct)
            || await Rows.AnyAsync(r => r.Id != row.Id && r.AccommodationId == accommodationId, ct))
            throw Invalid("octorate_preparation_reconcile");
        if (await db.OctorateConnections.IgnoreQueryFilters([Tenant]).AnyAsync(c =>
            c.OrgId == row.OrgId && c.Environment == _environment && !c.UsesMasterAccount, ct))
            throw Invalid("octorate_preparation_existing_account");
        row.AccommodationId = accommodationId;
        row.CandidateAccommodationIdsJson = null;
        await UpdateAsync(row, OctoratePreparationStatus.WaitingForLicense, null, ct);
        if (assignment is not null)
            await assignment.CommitAsync(ct);
    }

    public Task RunAsync(Guid batchId, string staffUserId, CancellationToken ct) =>
        RunBatchAsync(batchId, staffUserId, null, ct);

    public async Task VerifyPendingAsync(CancellationToken ct)
    {
        if (options.Value.MasterOrganizationId is null || string.IsNullOrWhiteSpace(options.Value.BillingNetworkName))
            return;

        var cutoff = Now.AddMinutes(-15);
        var due = await AwaitingVerification(cutoff).AsNoTracking()
            .OrderBy(row => row.UpdatedAt).ThenBy(row => row.Id).Take(25)
            .Select(row => new { row.Id, row.BatchId }).ToListAsync(ct);

        foreach (var batch in due.GroupBy(row => row.BatchId))
            await RunBatchAsync(batch.Key, null, batch.Select(row => row.Id).ToArray(), ct, cutoff);
        await QueueMissingActivationsAsync(ct);
    }

    // A preparation that became ready before its activation ran (or whose job was lost) is activated on a later pass: the activation is idempotent.
    private async Task QueueMissingActivationsAsync(CancellationToken ct)
    {
        if (jobs is null)
            return;

        var ready = await Rows.AsNoTracking()
            .Where(row => row.Status == OctoratePreparationStatus.Ready && row.AccommodationId != null
                && ConfirmedMappings.Any(m => m.OrgId == row.OrgId && m.PropertyId == row.PropertyId
                    && m.OctorateAccommodationId == row.AccommodationId && m.OctorateProductId != null))
            .OrderBy(row => row.UpdatedAt).Take(100).Select(row => row.Id).ToListAsync(ct);
        if (ready.Count == 0)
            return;

        var publications = ready.ToDictionary(OctorateLinkActivation.PublicationIdOf);
        var publicationIds = publications.Keys.ToArray();
        var published = await db.CalendarChangeProcesses.IgnoreQueryFilters([Tenant]).AsNoTracking()
            .Where(process => publicationIds.Contains(process.Id)).Select(process => process.Id).ToListAsync(ct);
        foreach (var preparationId in publications.Where(p => !published.Contains(p.Key)).Select(p => p.Value))
            jobs.Enqueue<OctorateLinkActivation>(activation => activation.RunAsync(preparationId, CancellationToken.None));
    }

    private IQueryable<OctoratePreparation> AwaitingVerification(DateTime cutoff) =>
        Rows.Where(row => row.Status == OctoratePreparationStatus.WaitingForLicense
            && row.AccommodationId != null && row.UpdatedAt <= cutoff);

    private async Task RunBatchAsync(Guid batchId, string? staffUserId, Guid[]? pendingIds, CancellationToken ct,
        DateTime cutoff = default)
    {
        await using var operation = pendingIds is null
            ? await LockAsync(batchId, ct)
            : await TryLockAsync(batchId, ct);
        if (operation is null)
            return;

        var candidates = pendingIds is null
            ? Rows.Where(row => row.Status != OctoratePreparationStatus.Ready)
            : AwaitingVerification(cutoff).Where(row => pendingIds.Contains(row.Id));
        var rows = await candidates.Where(row => row.BatchId == batchId).OrderBy(row => row.PropertyId).ToListAsync(ct);
        if (rows.Count == 0)
            return;

        var (masterId, billingNetwork) = await VerifyMasterAsync(rows, ct);
        OctorateProperty[]? masterInventory = null;
        foreach (var row in rows)
        {
            try
            {
                if (row.Status == OctoratePreparationStatus.NeedsReview && row.AccommodationId is null
                    && row.ErrorCode is EnvironmentCheckFailed or MasterCheckFailed or RateLimited)
                    await UpdateAsync(row, OctoratePreparationStatus.Queued, null, ct);

                var property = await ReadPropertyAsync(row, ct);
                if (staffUserId is not null && row.AccommodationId is null && (row.Status == OctoratePreparationStatus.Queued ||
                    (row.Status == OctoratePreparationStatus.NeedsReview && row.ErrorCode == "octorate_preparation_invalid_data") ||
                    (row.Status == OctoratePreparationStatus.ReconcileCreation && row.ErrorCode == LegacyCreationPreconditionFailed)))
                {
                    if (await IsLinkedAsync(row, ct))
                    {
                        await UpdateAsync(row, OctoratePreparationStatus.NeedsReview, "octorate_preparation_already_linked", ct);
                        continue;
                    }
                    if (await db.OctorateConnections.IgnoreQueryFilters([Tenant]).AnyAsync(c =>
                        c.OrgId == row.OrgId && c.Environment == _environment && !c.UsesMasterAccount, ct))
                    {
                        await UpdateAsync(row, OctoratePreparationStatus.NeedsReview, "octorate_preparation_existing_account", ct);
                        continue;
                    }
                    var request = await creator.BuildPreparationRequestAsync(property, staffUserId, billingNetwork, ct);
                    using (scope.Use(masterId))
                    {
                        masterInventory ??= await CheckAsync(row, OctoratePreparationOperation.ReadInventory, () => client.GetPropertiesAsync(ct));
                        var candidateIds = masterInventory.Where(p => NameAndAddressMatch(property, p)).Select(p => p.Id).Distinct().ToArray();
                        if (candidateIds.Length > 0)
                        {
                            row.CandidateAccommodationIdsJson = JsonSerializer.Serialize(candidateIds);
                            await UpdateAsync(row, OctoratePreparationStatus.ReconcileCreation, "octorate_preparation_candidate_found", ct);
                            continue;
                        }
                        await UpdateAsync(row, OctoratePreparationStatus.ReconcileCreation, "octorate_preparation_creation_uncertain", ct);
                        try
                        {
                            var created = await CheckAsync(row, OctoratePreparationOperation.CreateAccommodation, () => client.CreatePropertyAsync(request, ct));
                            row.AccommodationId = created.AccommodationId;
                            row.EncryptedRefreshToken = created.RefreshToken;
                            await UpdateAsync(row, OctoratePreparationStatus.WaitingForLicense, null, CancellationToken.None);
                        }
                        catch (OctorateNetworkUnknownException)
                        {
                            await UpdateAsync(row, OctoratePreparationStatus.ReconcileCreation, CreationPreconditionFailed,
                                CancellationToken.None, preserveOperationFailure: true);
                        }
                    }
                }

                if (row.AccommodationId is not null)
                    await VerifyAsync(row, property, masterId, billingNetwork, ct);
                else if (row.ErrorCode is EnvironmentCheckFailed or MasterCheckFailed)
                    await UpdateAsync(row, row.Status, null, ct);
            }
            catch (DomainRuleException)
            {
                await UpdateAsync(row, OctoratePreparationStatus.NeedsReview, "octorate_preparation_invalid_data", ct);
            }
            catch (OctorateRateLimitException)
            {
                await UpdateAsync(row, row.Status, PreserveLicenseBlock(row, RateLimited), CancellationToken.None, preserveOperationFailure: true);
                throw;
            }
            catch (OctorateException ex)
            {
                var status = ex is OctoratePropertyRejectedException
                    ? OctoratePreparationStatus.NeedsReview : row.Status;
                var code = ex is OctoratePropertyRejectedException ? "octorate_preparation_invalid_data" : ex.Code;
                await UpdateAsync(row, status, PreserveLicenseBlock(row, code), CancellationToken.None, preserveOperationFailure: true);
            }
        }
    }

    private async Task<(Guid MasterId, string BillingNetwork)> VerifyMasterAsync(
        IReadOnlyList<OctoratePreparation> rows, CancellationToken ct)
    {
        var checkingConfiguration = false;
        try
        {
            var settings = Settings();
            checkingConfiguration = true;
            if (rows.Any(HasCreationGrant))
            {
                var configuration = await client.GetPlatformConfigurationAsync(ct);
                OctorateEnvironments.EnsureMatches(ExpectedApiEnvironment, configuration);
                foreach (var row in rows)
                    row.LicenseApiPermission = configuration.LicensePermission;
            }
            else
            {
                using var master = scope.Use(settings.MasterId);
                OctorateEnvironments.EnsureMatches(ExpectedApiEnvironment, await client.GetConfigurationAsync(ct));
            }
            return settings;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var code = exception switch
            {
                OctorateWrongEnvironmentException => EnvironmentCheckFailed,
                OctorateRateLimitException rateLimit => rateLimit.Code,
                _ => MasterCheckFailed,
            };
            var now = Now;
            foreach (var row in rows)
            {
                if (row.Status == OctoratePreparationStatus.Queued)
                    row.Status = OctoratePreparationStatus.NeedsReview;
                else if (row.ErrorCode is not (null or EnvironmentCheckFailed or MasterCheckFailed or RateLimited))
                    continue;

                row.ErrorCode = code;
                row.LastCheckedAt = now;
                row.LastFailedOperation = checkingConfiguration ? OctoratePreparationOperation.ReadConfiguration : null;
                row.LastUpstreamStatusCode = (exception as OctorateException)?.OctorateStatusCode;
                row.UpdatedAt = now;
            }

            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task VerifyAsync(OctoratePreparation row, Property property, Guid masterId, string billingNetwork, CancellationToken ct)
    {
        var acc = row.AccommodationId!;
        row.ErrorCode = null;
        var grantUpdatedAt = await ManagedConsentVersionAsync(row.OrgId, ct);
        var usesCreationGrant = !grantUpdatedAt.HasValue && HasCreationGrant(row);
        OctorateRoom[] rooms;
        using (grantUpdatedAt.HasValue || usesCreationGrant ? scope.UsePreparation(row.OrgId, acc) : scope.Use(masterId))
        {
            var external = await CheckAsync(row, OctoratePreparationOperation.ReadAccommodation, () => client.GetPropertyAsync(acc, ct));
            // A creation grant authorizes this exact accommodation independently of its access network.
            if (external.Id != acc || (!usesCreationGrant && external.NetworkAccessEnabled == false))
            {
                await UpdateAsync(row, OctoratePreparationStatus.WaitingForLicense, NetworkAccessDisabled, ct);
                return;
            }
            if (external.BillingNetworkName is { } network && network != billingNetwork)
            {
                await UpdateAsync(row, OctoratePreparationStatus.WaitingForLicense, NetworkMismatch, ct);
                return;
            }

            row.AccommodationVerifiedAt = Now;
            row.VerifiedLicenseTier = null;
            row.VerifiedRoomsLimit = null;
            row.VerifiedLicenseExpiry = null;
            row.InventoryRoomCount = null;
            var license = await CheckAsync(row, OctoratePreparationOperation.ReadLicense, () => client.GetAccommodationLicenseAsync(acc, ct));
            var tier = license.Tier?.Trim().ToUpperInvariant();
            row.VerifiedLicenseTier = tier switch
            {
                null or "" => null,
                "FREE" or "BASIC" or "PRO" or "ENTERPRISE" or "PREMIUM" => tier,
                _ => "other",
            };
            row.VerifiedRoomsLimit = license.RoomsLimit;
            row.VerifiedLicenseExpiry = license.ExpireDay;
            logger?.LogInformation("Octorate preparation {PreparationId} license: {Tier}, room limit {RoomsLimit}, expiry {ExpireDay}",
                row.Id, row.VerifiedLicenseTier ?? "missing", license.RoomsLimit, license.ExpireDay);
            var block = LicenseBlock(row.VerifiedLicenseTier, license.ExpireDay, DateOnly.FromDateTime(row.AccommodationVerifiedAt.Value));
            if (block is not null)
            {
                row.Status = OctoratePreparationStatus.WaitingForLicense;
                row.ErrorCode = block == "UnconfirmedTier" ? LicenseUnconfirmed : LicenseInactive;
                if (usesCreationGrant)
                    await ReadInventoryAsync(row, acc, ct);
                await UpdateAsync(row, OctoratePreparationStatus.WaitingForLicense, row.ErrorCode, ct);
                return;
            }
            rooms = await ReadInventoryAsync(row, acc, ct);
            if (rooms.Length == 0 && row.ProductCreationRequestedAt is null && row.ProductSelectionId is null)
            {
                row.ProductCreationRequestedAt = Now;
                await db.SaveChangesAsync(ct);
                var room = new OctorateRoomCreate
                {
                    Name = property.Name,
                    RateNames = new Dictionary<string, string> { ["IT"] = property.Name },
                    Adults = property.MaxGuests,
                    Bedrooms = property.Bedrooms,
                    Beds = property.Beds ?? property.MaxGuests,
                    Bathrooms = property.Bathrooms,
                    ListOnOctorateSalesPages = false,
                };
                await CheckAsync(row, OctoratePreparationOperation.CreateRoom, () => client.CreateRoomAsync(acc, room, ct));
                rooms = await ReadInventoryAsync(row, acc, ct);
            }
        }
        if (rooms.Length == 0 && row.ProductCreationRequestedAt > Now.AddHours(-1))
        {
            await UpdateAsync(row, OctoratePreparationStatus.WaitingForLicense, "octorate_preparation_product_pending", ct);
            return;
        }
        var product = SelectRoom(rooms, property.Name, row.ProductSelectionId);
        if (product is null)
        {
            await UpdateAsync(row, OctoratePreparationStatus.NeedsReview, RoomRequired, ct);
            return;
        }

        await using var assignment = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.PropertyPreparation, $"assignment-org:{_environment}:{row.OrgId:N}"),
            (PostgresAdvisoryLocks.Scope.PropertyPreparation, $"assignment-acc:{_environment}:{acc}"));
        var connection = await db.OctorateConnections.IgnoreQueryFilters([Tenant]).AsNoTracking()
            .Where(c => c.OrgId == row.OrgId && c.Environment == _environment)
            .Select(c => new { c.Id, c.UsesMasterAccount, GrantUpdatedAt = c.HasManagedConsent ? (DateTime?)c.UpdatedAt : null }).SingleOrDefaultAsync(ct);
        if (await IsAssignedAsync(acc, ct) || await IsLinkedAsync(row, ct))
            await UpdateAsync(row, OctoratePreparationStatus.NeedsReview, "octorate_preparation_already_linked", ct);
        else if (connection is { UsesMasterAccount: false })
            await UpdateAsync(row, OctoratePreparationStatus.NeedsReview, "octorate_preparation_existing_account", ct);
        else if (connection?.GrantUpdatedAt != grantUpdatedAt)
            // The agency connection changed while we read the rooms. Verify the same ID with its current grant.
            await UpdateAsync(row, OctoratePreparationStatus.WaitingForLicense, null, ct);
        else
        {
            var connectionId = connection?.Id;
            if (connectionId is null)
            {
                var proxy = new OctorateConnection
                {
                    OrgId = row.OrgId,
                    Environment = _environment,
                    UsesMasterAccount = true,
                    Status = OctorateConnectionStatus.Connected,
                    CreatedAt = Now,
                    UpdatedAt = Now,
                };
                db.OctorateConnections.Add(proxy);
                connectionId = proxy.Id;
            }
            db.OctorateListingMappings.Add(new OctorateListingMapping
            {
                OrgId = row.OrgId,
                ConnectionId = connectionId.Value,
                PropertyId = property.Id,
                OctorateAccommodationId = acc,
                OctorateProductId = product,
                Status = OctorateMappingStatus.Confirmed,
                ConfirmedAt = Now,
                SnapshotName = property.Name[..Math.Min(property.Name.Length, OctorateListingMapping.SnapshotNameMaxLength)],
            });
            await UpdateAsync(row, OctoratePreparationStatus.Ready, null, ct);
        }
        if (assignment is not null)
            await assignment.CommitAsync(ct);
        if (row.Status == OctoratePreparationStatus.Ready)
            jobs?.Enqueue<OctorateLinkActivation>(activation => activation.RunAsync(row.Id, CancellationToken.None));
    }

    private Task<DateTime?> ManagedConsentVersionAsync(Guid orgId, CancellationToken ct) =>
        db.OctorateConnections.IgnoreQueryFilters([Tenant]).Where(c => c.OrgId == orgId && c.Environment == _environment
            && c.UsesMasterAccount && c.HasManagedConsent).Select(c => (DateTime?)c.UpdatedAt).SingleOrDefaultAsync(ct);

    private static bool HasCreationGrant(OctoratePreparation row) =>
        row.AccommodationId is not null && !string.IsNullOrWhiteSpace(row.EncryptedRefreshToken);

    private async Task<OctorateRoom[]> ReadInventoryAsync(OctoratePreparation row, string accommodationId, CancellationToken ct)
    {
        row.InventoryRoomCount = null;
        var rooms = await CheckAsync(row, OctoratePreparationOperation.ReadRooms, () => client.GetRoomsAsync(accommodationId, ct));
        row.InventoryRoomCount = rooms.Where(room => room.IsRoom).Select(room => room.Id).Distinct().Count();
        return rooms;
    }

    // A denied inventory read still leaves the independently verified license as the blocker.
    private static string PreserveLicenseBlock(OctoratePreparation row, string failure) =>
        row.ErrorCode is LicenseInactive or LicenseUnconfirmed ? row.ErrorCode : failure;

    internal static string? ObservedLicenseBlock(string? error, DateTime? verifiedAt, string? tier, DateOnly? expiry) =>
        error is LicenseInactive or LicenseUnconfirmed && verifiedAt.HasValue
            ? LicenseBlock(tier, expiry, DateOnly.FromDateTime(verifiedAt.Value)) : null;

    // roomsLimit is not a gate: on 2026-12-04 an ENTERPRISE accommodation reporting roomsLimit 0 accepted
    // POST /rest/v3/roomrates and listed the new room (Octorate request d088001e-fcd2-45d6-acfe-73e281cb0538).
    private static string? LicenseBlock(string? tier, DateOnly? expiry, DateOnly checkDay)
    {
        if (tier is null)
            return "UnconfirmedTier";
        if (tier == "FREE")
            return "FreeTier";
        return expiry < checkDay ? "Expired" : null;
    }

    private Task<bool> IsAssignedAsync(string acc, CancellationToken ct) =>
        ConfirmedMappings.AnyAsync(mapping => mapping.OctorateAccommodationId == acc, ct);

    private Task<bool> IsLinkedAsync(OctoratePreparation row, CancellationToken ct) =>
        ConfirmedMappings.AnyAsync(mapping => mapping.OrgId == row.OrgId && mapping.PropertyId == row.PropertyId, ct);

    private async Task<Property> ReadPropertyAsync(OctoratePreparation row, CancellationToken ct) =>
        await PublishedShortRentProperties.SingleOrDefaultAsync(p => p.Id == row.PropertyId && p.OrgId == row.OrgId, ct)
        ?? throw new DomainRuleException("octorate_preparation_invalid_data", "PropertyImportInvalid");

    private async Task UpdateAsync(OctoratePreparation row, OctoratePreparationStatus status, string? code, CancellationToken ct,
        bool preserveOperationFailure = false)
    {
        row.Status = status;
        row.ErrorCode = code;
        if (!preserveOperationFailure)
        {
            row.LastFailedOperation = null;
            row.LastUpstreamStatusCode = null;
        }
        row.UpdatedAt = Now;
        await db.SaveChangesAsync(ct);
    }

    private async Task<T> CheckAsync<T>(OctoratePreparation row, OctoratePreparationOperation operation, Func<Task<T>> check)
    {
        var checkedAt = Now;
        try
        {
            var result = await check();
            row.LastCheckedAt = checkedAt;
            return result;
        }
        catch (OctorateException exception)
        {
            row.LastCheckedAt = checkedAt;
            row.LastFailedOperation = exception.FromPropertyRefresh ? OctoratePreparationOperation.RefreshPropertyToken : operation;
            row.LastUpstreamStatusCode = exception.OctorateStatusCode;
            throw;
        }
    }

    private (Guid MasterId, string BillingNetwork) Settings() =>
        options.Value.MasterOrganizationId is { } id && id != Guid.Empty && options.Value.BillingNetworkName?.Trim() is { Length: > 0 and <= 64 } network
            ? (id, network) : throw Invalid("octorate_preparation_not_configured");

    private async Task<IAsyncDisposable> LockAsync(Guid batchId, CancellationToken ct) =>
        await TryLockAsync(batchId, ct) ?? throw Invalid("octorate_preparation_busy");

    private Task<IAsyncDisposable?> TryLockAsync(Guid batchId, CancellationToken ct) =>
        PostgresAdvisoryLocks.TryAcquireSessionLockAsync(db, PostgresAdvisoryLocks.Scope.PropertyPreparation, batchId.ToString("N"), ct);

    private static bool NameAndAddressMatch(Property p, OctorateProperty external) =>
        string.Equals(p.Name.Trim(), external.Name?.Trim(), StringComparison.OrdinalIgnoreCase)
        && string.Equals(p.Address.Trim(), external.Address?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool Matches(Property p, OctorateProperty external) =>
        NameAndAddressMatch(p, external)
        && string.Equals(p.City.Trim(), external.City?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static DomainConflictException Invalid(string code) => new(code, "OctoratePreparationUnavailable");
}
