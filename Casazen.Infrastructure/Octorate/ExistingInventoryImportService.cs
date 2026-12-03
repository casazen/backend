using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Octorate;

/// <summary>
/// <see cref="IExistingInventoryImportService"/> (E02/F01/US03, D6, ADR-023, ADR-027): the <c>onOtas</c> scenario of the connect wizard.
/// It follows the access to each OTA channel (a durable handoff to the Octorate panel, or «Collega da CasaZen» for a portal that needs only the
/// id of the property on it), then imports rooms, reservations and calendars for confirmed accommodations in the selected properties.
/// </summary>
/// <remarks>
/// <para><b>Never a creation to fix an import.</b> The import calls Octorate for the read of the connections and the four operations of the D6
/// sequence (<see cref="OctorateD6Operation"/>). The one create is
/// <see cref="ConnectChannelAsync"/>: the connection of a channel on an accommodation, made only on the host's explicit «Collega», with the id of
/// the property on the portal the host typed, never a second one of the same channel on an accommodation, and never from a state, an error or a
/// retry of the import. Nothing here creates a property or a listing, or publishes or pushes content; the guard for the creation of a property on
/// Octorate is <see cref="IInventoryScenarioGuard"/>.</para>
/// <para><b>Durable.</b> A step is written before it runs and its result after it, item by item; the stamps of
/// <see cref="OctorateInventoryImportItem"/> say what is done, and nothing with a stamp is asked again. A command that finds another one
/// working on the same channel (the session lock of the channel) leaves it alone.</para>
/// <para><b>The shared context.</b> <see cref="IBookingImportService.ImportAllAsync"/> clears the change tracker of the context it shares with
/// this class, so the work that surrounds it saves first, keeps only ids across the call and loads the rows again after it.</para>
/// <para><b>Fail closed.</b> An operation whose capability flag is off (<see cref="OctorateExistingInventoryOptions"/>) is not called: the
/// channel stops with <c>d6_operation_unverified</c>. The error of an operation is classified once, in <see cref="Classify"/>: the rate limit,
/// the refusal of the token and the wrong environment stop the whole channel for this command; the others stop the item only.</para>
/// </remarks>
public sealed class ExistingInventoryImportService(
    AppDbContext db,
    IOctorateApiClient client,
    IOctorateOrgScope orgScope,
    IChannelMappingService mappings,
    IBookingImportService bookings,
    IChannelAccessHandoff handoff,
    IHostScopeResolver hostScopeResolver,
    IOptions<OctorateOptions> options,
    TimeProvider timeProvider,
    ILogger<ExistingInventoryImportService> logger,
    IHostEnvironment environment) : IExistingInventoryImportService
{
    public const int MaxChannelsPerBatch = 20;

    public const int MaxAssignmentsPerRequest = 500;

    public const int MaxConnectionsPerRequest = 50;

    public const int HotelIdMaxLength = 64;

    private static readonly IReadOnlySet<string> NoTokenRoles = new HashSet<string>(StringComparer.Ordinal);

    private static readonly IReadOnlySet<string> NoIds = new HashSet<string>(StringComparer.Ordinal);

    private static readonly EventId AuditEvent = new(52_311, "OctorateExistingInventoryAudit");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly OctorateEnvironment _environment = OctorateEnvironments.Of(environment);

    private OctorateExistingInventoryOptions Settings => options.Value.ExistingInventory;

    public async Task<ExistingInventoryBatchView> CreateBatchAsync(
        ExistingInventoryCaller caller,
        IReadOnlyCollection<string> channelCodes,
        ExistingInventoryScope scope,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(channelCodes);
        ArgumentNullException.ThrowIfNull(scope);

        var codes = await ValidChannelsAsync(channelCodes, ct);
        var reach = await ReachAsync(caller, ct);
        var propertyIds = await ResolveScopeAsync(caller, reach, scope, ct);

        var eligible = ConfirmedMappings(db, caller.OrgId, scope.Kind == OctorateInventoryScopeKind.AllInventory ? null : propertyIds, _environment);
        if (scope.Kind == OctorateInventoryScopeKind.AllInventory)
            eligible = eligible.Where(m => !db.OctorateInventoryIntents.Any(i => i.OrgId == caller.OrgId
                && i.PropertyId == m.PropertyId && i.Scenario != OctorateInventoryScenario.OnOtas));
        var mapped = await eligible.Select(m => m.PropertyId!.Value).Distinct().OrderBy(id => id).ToListAsync(ct);
        if (mapped.Count == 0 || (scope.Kind != OctorateInventoryScopeKind.AllInventory && mapped.Count != propertyIds.Count))
            throw MappingRequired();
        propertyIds = mapped;

        var now = Now();
        var batch = new OctorateInventoryImportBatch
        {
            OrgId = caller.OrgId,
            ScopeKind = scope.Kind,
            ScopeGroup = scope.Kind == OctorateInventoryScopeKind.Group ? Cut(scope.Group, OctorateInventoryImportBatch.GroupMaxLength) : null,
            ScopePropertyIdsJson = JsonSerializer.Serialize(propertyIds, Json),
            CreatedByUserId = Cut(caller.UserId, OctorateInventoryImportBatch.UserIdMaxLength) ?? caller.UserId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        foreach (var code in codes)
        {
            batch.Channels.Add(new OctorateInventoryImportChannel
            {
                OrgId = caller.OrgId,
                ChannelCode = code,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }

        db.OctorateInventoryImportBatches.Add(batch);

        if (scope.Kind == OctorateInventoryScopeKind.Properties)
            await DeclareOnOtasAsync(caller, propertyIds, overwrite: true, now, ct);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (OrgTeamAccess.IsUniqueViolation(ex, OctorateInventoryIntent.PropertyIndexName))
        {
            throw IntentConflict();
        }

        Audit("batch-created", caller.OrgId, batch.Id, null, codes.Count, caller.UserId);
        return await ViewAsync(caller, batch.Id, ct);
    }

    public async Task<ExistingInventoryBatchView> GetBatchAsync(ExistingInventoryCaller caller, Guid batchId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var batch = await LoadBatchAsync(caller.OrgId, batchId, ct);
        await AuthorizeAsync(caller, batch, ct);

        var changed = false;
        if (Ordered(batch).Any(c => c.PanelStepId != null && !HasVerifiedAccess(c) && c.Status != OctorateInventoryImportStatus.Completed)
            && (await BatchAccommodationsAsync(batch, ct)).Count > 0)
        {
            foreach (var channel in Ordered(batch))
                changed |= await SyncAccessAsync(batch.OrgId, channel, verifyIfDue: true, ct);
        }

        if (changed)
        {
            ApplyBatchStatus(batch);
            await db.SaveChangesAsync(ct);
        }

        return await ViewAsync(caller, batch.Id, ct);
    }

    public async Task<ChannelAccessStartResult> StartChannelAccessAsync(
        ExistingInventoryCaller caller,
        Guid batchId,
        string channelCode,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var batch = await LoadBatchAsync(caller.OrgId, batchId, ct);
        await AuthorizeAsync(caller, batch, ct);
        var channel = ChannelOf(batch, channelCode);

        await RequireAccommodationsAsync(batch, ct);
        if (await AccessAlreadyGivenAsync(batch, channel, ct))
            return new ChannelAccessStartResult(channel.ChannelCode, true, null, null);

        var start = await StartAccessStepAsync(batch, channel, ct);
        Audit("access-started", batch.OrgId, batch.Id, channel.ChannelCode, 0, caller.UserId);
        return new ChannelAccessStartResult(channel.ChannelCode, false, start.HandoffMode, start.PanelUrl);
    }

    public async Task<ExistingInventoryBatchView> ConnectChannelAsync(
        ExistingInventoryCaller caller,
        Guid batchId,
        string channelCode,
        IReadOnlyCollection<ExistingInventoryConnectTarget> accommodations,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var targets = CheckedTargets(accommodations);
        var batch = await LoadBatchAsync(caller.OrgId, batchId, ct);
        await AuthorizeAsync(caller, batch, ct);
        var channel = ChannelOf(batch, channelCode);

        var allowed = await RequireAccommodationsAsync(batch, ct);
        var unknown = targets.Where(target => !allowed.ContainsKey(target.AccommodationId)).Select(target => target.AccommodationId).ToList();
        if (unknown.Count > 0)
            throw AccommodationUnknown(unknown);
        var accessVerified = await AccessAlreadyGivenAsync(batch, channel, ct);
        var recorded = ParseAccommodationIds(channel.ConnectedAccommodationIdsJson);
        if (accessVerified && targets.All(target => recorded.Contains(target.AccommodationId)))
            return await ViewAsync(caller, batch.Id, ct);

        await EnsureConnectableAsync(channel.ChannelCode, ct);
        var created = await ConnectAccommodationsAsync(batch.OrgId, batch.Id, channel, targets, ct);

        if (!accessVerified)
            await StartAccessStepAsync(batch, channel, ct);
        Audit("channel-connected", batch.OrgId, batch.Id, channel.ChannelCode, created, caller.UserId);
        return await ViewAsync(caller, batch.Id, ct);
    }

    private async Task<bool> AccessAlreadyGivenAsync(OctorateInventoryImportBatch batch, OctorateInventoryImportChannel channel, CancellationToken ct)
    {
        if (!HasVerifiedAccess(channel))
        {
            var snapshot = await handoff.GetAsync(batch.OrgId, batch.Id, channel.ChannelCode, verifyIfDue: false, ct);
            if (ApplyAccess(channel, snapshot))
            {
                ApplyBatchStatus(batch);
                await db.SaveChangesAsync(ct);
            }
        }

        return HasVerifiedAccess(channel);
    }

    private async Task<ChannelAccessHandoffStart> StartAccessStepAsync(
        OctorateInventoryImportBatch batch,
        OctorateInventoryImportChannel channel,
        CancellationToken ct)
    {
        var start = await handoff.StartAsync(batch.OrgId, channel.ChannelCode, new ChannelAccessResumePoint(batch.Id, channel.ChannelCode), ct);
        var now = Now();
        channel.PanelStepId = start.StepId;
        channel.AccessStartedAt ??= now;
        if (channel.AccessState == ChannelAccessState.NotStarted)
            channel.AccessState = ChannelAccessState.Waiting;
        SetStatus(channel, OctorateInventoryImportStatus.AwaitingChannelAccess, null);
        ApplyBatchStatus(batch);
        await db.SaveChangesAsync(ct);
        return start;
    }

    /// <summary>
    /// The connection of the channel on each accommodation that has none, made under the lock of the channel of the org, and every accommodation
    /// connected or found recorded on the channel of the batch. Returns how many connections were created.
    /// </summary>
    /// <remarks>
    /// <para><b>Never a second connection.</b> Inside the lock the connections of each previously unrecorded target are read, so a «Collega» that waited for another
    /// one finds the connections that one made; an accommodation the channel of the batch already records is not connected again either (the list
    /// of Octorate may lag just after a create). An accommodation that has a connection of the channel, whatever its state, is only recorded.</para>
    /// <para><b>Nothing forgotten.</b> Each accommodation is saved as soon as its connection is made, without the token of the request (the
    /// connection exists whether or not the request is still there), and what was saved is committed before a failure of Octorate, or a request
    /// closed, is raised as it is: the next «Collega» then finds those connections and makes only the missing ones.</para>
    /// <para>What is sent is the portal code, the id of the property on the portal and nothing else: the client creates the connection with the
    /// pulls off and no content (<c>OctorateApiClient.ConnectionCreateBody</c>), never with a username or a password.</para>
    /// </remarks>
    private async Task<int> ConnectAccommodationsAsync(
        Guid orgId,
        Guid batchId,
        OctorateInventoryImportChannel channel,
        IReadOnlyList<ConnectTarget> targets,
        CancellationToken ct)
    {
        var code = channel.ChannelCode;
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db,
            ct,
            (PostgresAdvisoryLocks.Scope.OctorateInventoryConnect, $"{orgId:N}:{code}"));

        await db.Entry(channel).ReloadAsync(ct);
        var connected = new SortedSet<string>(ParseAccommodationIds(channel.ConnectedAccommodationIdsJson), StringComparer.Ordinal);
        var created = 0;
        try
        {
            using var scope = orgScope.Use(orgId);
            foreach (var target in targets)
            {
                if (connected.Contains(target.AccommodationId))
                    continue;
                var existing = await client.ListConnectionsAsync(target.AccommodationId, ct);
                if (!existing.Any(c => c.PortalCode == code))
                {
                    await client.CreateConnectionAsync(target.AccommodationId, new OctorateConnectionCreate(code, target.HotelId, null, null), ct);
                    created++;
                    logger.LogInformation(
                        "Existing inventory of org {OrgId}, batch {BatchId}, channel {ChannelCode}: connection created on accommodation {AccommodationId}",
                        orgId, batchId, code, target.AccommodationId);
                }

                connected.Add(target.AccommodationId);
                channel.ConnectedAccommodationIdsJson = JsonSerializer.Serialize(connected, Json);
                channel.UpdatedAt = Now();
                await db.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is OctorateException or OperationCanceledException)
        {
            if (transaction is not null)
                await transaction.CommitAsync(CancellationToken.None);

            logger.LogWarning(
                "Existing inventory of org {OrgId}, batch {BatchId}, channel {ChannelCode}: «Collega» stopped after {Created} connections ({Error})",
                orgId, batchId, code, created, ex is OctorateException octorate ? octorate.Code : "request_closed");
            throw;
        }

        if (transaction is not null)
            await transaction.CommitAsync(ct);

        return created;
    }

    private async Task EnsureConnectableAsync(string channelCode, CancellationToken ct)
    {
        var portal = await db.MarketplacePortals.AsNoTracking().FirstOrDefaultAsync(p => p.PortalCode == channelCode, ct);
        if (portal is null || !MarketplaceCardRules.ConnectsByPropertyId(portal))
            throw new DomainRuleException("existing_inventory_connect_not_supported", "ExistingInventoryConnectNotSupported");
    }

    private async Task<Dictionary<string, Guid>> RequireAccommodationsAsync(OctorateInventoryImportBatch batch, CancellationToken ct)
    {
        var confirmed = await BatchAccommodationsAsync(batch, ct);
        return confirmed.Count > 0 ? confirmed : throw MappingRequired();
    }

    private async Task<Dictionary<string, Guid>> BatchAccommodationsAsync(OctorateInventoryImportBatch batch, CancellationToken ct)
    {
        var selected = ScopeIds(batch);
        var confirmed = await ConfirmedMappings(db, batch.OrgId, selected, _environment)
            .Select(m => new { m.PropertyId, m.OctorateAccommodationId }).ToListAsync(ct);
        if (confirmed.Select(m => m.PropertyId).Distinct().Count() != selected.Count)
            return [];
        return confirmed.ToDictionary(m => m.OctorateAccommodationId, m => m.PropertyId!.Value, StringComparer.Ordinal);
    }

    private static DomainConflictException MappingRequired() =>
        new("existing_inventory_mapping_required", "ExistingInventoryMappingRequired");

    private static IQueryable<OctorateListingMapping> ConfirmedMappings(AppDbContext context, Guid orgId,
        IReadOnlyCollection<Guid>? propertyIds, OctorateEnvironment environment)
    {
        var mappings = from mapping in context.OctorateListingMappings.AsNoTracking()
                       join account in context.OctorateConnections on mapping.ConnectionId equals account.Id
                       join property in context.Properties on mapping.PropertyId equals (Guid?)property.Id
                       where mapping.OrgId == orgId && account.OrgId == orgId && property.OrgId == orgId && property.IsActive
                           && account.Environment == environment && account.Status == OctorateConnectionStatus.Connected
                           && mapping.Status == OctorateMappingStatus.Confirmed
                       select mapping;
        return propertyIds is null ? mappings : mappings.Where(m => propertyIds.Contains(m.PropertyId!.Value));
    }

    internal static async Task<HashSet<string>> ConfirmedAccommodationsAsync(AppDbContext context, Guid orgId,
        IReadOnlyCollection<Guid>? propertyIds, OctorateEnvironment environment, CancellationToken ct) =>
        (await ConfirmedMappings(context, orgId, propertyIds, environment)
            .Select(m => m.OctorateAccommodationId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The accommodations of a «Collega», trimmed and ordered by id (two requests create in the same order): 1 to <see cref="MaxConnectionsPerRequest"/>
    /// (422 <c>existing_inventory_connect_empty</c>), each an id Octorate could give (422 <c>existing_inventory_accommodation_unknown</c>), named once and
    /// with the id of the property on the portal of 1 to <see cref="HotelIdMaxLength"/> letters, digits, dots, underscores or hyphens (422
    /// <c>existing_inventory_hotel_id_invalid</c>, with the accommodations concerned).
    /// </summary>
    private static List<ConnectTarget> CheckedTargets(IReadOnlyCollection<ExistingInventoryConnectTarget>? accommodations)
    {
        if (accommodations is null || accommodations.Count is 0 or > MaxConnectionsPerRequest)
            throw new DomainRuleException("existing_inventory_connect_empty", "ExistingInventoryConnectEmpty", MaxConnectionsPerRequest);

        var targets = accommodations
            .Select(a => new ConnectTarget(a?.AccommodationId?.Trim() ?? string.Empty, a?.HotelId?.Trim() ?? string.Empty))
            .ToList();

        var malformed = targets.Where(t => t.AccommodationId.Length is 0 or > OctorateInventoryImportItem.IdMaxLength).ToList();
        if (malformed.Count > 0)
            throw AccommodationUnknown([.. malformed.Select(t => Cut(t.AccommodationId, OctorateInventoryImportItem.IdMaxLength) ?? string.Empty)]);

        var twice = targets.GroupBy(t => t.AccommodationId, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key);
        var invalid = targets.Where(t => !IsHotelId(t.HotelId)).Select(t => t.AccommodationId).Concat(twice).Distinct(StringComparer.Ordinal).ToList();
        if (invalid.Count > 0)
        {
            throw new DomainRuleException("existing_inventory_hotel_id_invalid", "ExistingInventoryHotelIdInvalid", HotelIdMaxLength)
            {
                Extensions = new Dictionary<string, object?> { ["accommodations"] = invalid },
            };
        }

        return [.. targets.OrderBy(t => t.AccommodationId, StringComparer.Ordinal)];
    }

    private static bool IsHotelId(string value) =>
        value.Length is > 0 and <= HotelIdMaxLength && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static DomainRuleException AccommodationUnknown(IReadOnlyList<string> accommodations) =>
        new("existing_inventory_accommodation_unknown", "ExistingInventoryAccommodationUnknown")
        {
            Extensions = new Dictionary<string, object?> { ["accommodations"] = accommodations },
        };

    public async Task<ExistingInventoryBatchView> ConfirmChannelAccessAsync(
        ExistingInventoryCaller caller,
        Guid batchId,
        string channelCode,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var batch = await LoadBatchAsync(caller.OrgId, batchId, ct);
        await AuthorizeAsync(caller, batch, ct);
        var channel = ChannelOf(batch, channelCode);

        await RequireAccommodationsAsync(batch, ct);
        await handoff.ConfirmAsync(batch.OrgId, batch.Id, caller.UserId, channel.ChannelCode, ct);
        var snapshot = await handoff.GetAsync(batch.OrgId, batch.Id, channel.ChannelCode, verifyIfDue: false, ct);
        ApplyAccess(channel, snapshot);
        ApplyBatchStatus(batch);
        await db.SaveChangesAsync(ct);

        Audit("access-confirmed", batch.OrgId, batch.Id, channel.ChannelCode, 0, caller.UserId);
        return await ViewAsync(caller, batch.Id, ct);
    }

    public async Task<ExistingInventoryBatchView> RunAsync(
        ExistingInventoryCaller caller,
        Guid batchId,
        CancellationToken ct,
        IReadOnlyCollection<string>? retryUnknown = null)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var batch = await LoadBatchAsync(caller.OrgId, batchId, ct);
        await AuthorizeAsync(caller, batch, ct);
        var retry = NormalizeIds(retryUnknown);
        var confirmed = await RequireAccommodationsAsync(batch, ct);

        foreach (var channel in Ordered(batch))
            await SyncAccessAsync(batch.OrgId, channel, verifyIfDue: true, ct);

        ApplyBatchStatus(batch);
        await db.SaveChangesAsync(ct);

        var ready = Ordered(batch).Where(c => NeedsRoomImport(c, confirmed.Keys)).Select(c => c.Id).ToList();
        if (ready.Count == 0 && !batch.Channels.Any(c => c.RoomsImportedAt is not null))
            throw new DomainConflictException("existing_inventory_access_pending", "ExistingInventoryAccessPending");

        foreach (var channelId in ready)
        {
            var code = batch.Channels.First(c => c.Id == channelId).ChannelCode;
            await using var channelLock = await TryLockAsync(batch.OrgId, code, ct);
            if (channelLock is null)
            {
                logger.LogInformation("Existing inventory of org {OrgId}, channel {ChannelCode}: another command is working on it", batch.OrgId, code);
                continue;
            }

            await RunChannelRoomsAsync(caller, batch.Id, channelId, retry, ct);
        }

        await RefreshBatchStatusAsync(batch.OrgId, batch.Id, ct);
        return await ViewAsync(caller, batch.Id, ct);
    }

    private static bool NeedsRoomImport(OctorateInventoryImportChannel channel, IEnumerable<string> accommodations) =>
        HasVerifiedAccess(channel)
        && (channel.RoomsImportedAt is null || accommodations.Except(channel.Items.Select(i => i.OctorateAccommodationId)).Any()
            || (channel.Status != OctorateInventoryImportStatus.Completed && channel.Items.Any(i => i.RoomsImportedAt is null)));

    private async Task RunChannelRoomsAsync(ExistingInventoryCaller caller, Guid batchId, Guid channelId, IReadOnlySet<string> retry, CancellationToken ct)
    {
        var orgId = caller.OrgId;
        var channel = await LoadChannelAsync(orgId, channelId, ct);
        var batch = await db.OctorateInventoryImportBatches.AsNoTracking().FirstAsync(b => b.OrgId == orgId && b.Id == batchId, ct);

        var firstPass = channel.RoomsImportedAt is null;
        if (firstPass)
        {
            SetStatus(channel, OctorateInventoryImportStatus.ImportingRooms, null);
            await db.SaveChangesAsync(ct);
        }

        var authorized = new List<OctorateConnectionSummary>();
        var accommodations = await RequireAccommodationsAsync(batch, ct);
        try
        {
            using var accountScope = orgScope.Use(orgId);
            foreach (var accommodation in accommodations.Keys.Order(StringComparer.Ordinal))
            {
                var connections = await client.ListConnectionsAsync(accommodation, ct);
                authorized.AddRange(connections.Where(c => c.PortalCode == channel.ChannelCode && c.IsConnected)
                    .Select(c => new OctorateConnectionSummary(c.ConnectionId, c.PortalCode, accommodation, c.HotelId, c.Status, c.UserLogged, c.LoginAt)));
            }
        }
        catch (OctorateException ex)
        {
            await StopChannelAsync(channel, Classify(ex), ct);
            return;
        }

        var rows = await RowsAsync(orgId, ct);
        var scope = new BatchScope(await IntentsAsync(orgId, ct), ScopeIds(batch));
        var audience = await AudienceAsync(caller, rows, ct);
        authorized = authorized.Where(c => rows.TryGetValue(c.AccommodationId, out var row)
                && row.Property?.Id == accommodations[c.AccommodationId])
            .GroupBy(c => c.Id, StringComparer.Ordinal)
            .Where(group => group.Select(c => c.AccommodationId).Distinct(StringComparer.Ordinal).Count() == 1)
            .Select(group => group.First()).ToList();
        await AddItemsAsync(batch, channel, authorized, rows, scope, audience, ct);

        var authorizedIds = authorized.Select(c => (c.AccommodationId, c.Id)).ToHashSet();
        var toImport = channel.Items
            .Where(i => i.RoomsImportedAt is null && authorizedIds.Contains((i.OctorateAccommodationId, i.OctorateConnectionId)) && Covers(i.OctorateAccommodationId, rows, scope, audience))
            .OrderBy(i => i.OctorateConnectionId, StringComparer.Ordinal)
            .ToList();
        var failures = new List<Failure>();
        Failure? stop = null;
        var imported = 0;
        foreach (var item in toImport)
        {
            var failure = await DoD6Async(orgId, channel, item, OctorateD6Operation.ImportRooms, retry.Contains(item.OctorateAccommodationId), ct);
            if (failure is null)
            {
                imported++;
                continue;
            }

            failures.Add(failure);
            if (failure.StopsChannel)
            {
                stop = failure;
                break;
            }
        }

        if (stop is not null)
        {
            await StopChannelAsync(channel, stop, ct);
            return;
        }

        if (!channel.Items.Any(i => i.RoomsImportedAt is not null && accommodations.ContainsKey(i.OctorateAccommodationId)))
        {
            var why = failures.Count > 0 ? WorstOf(failures) : new Failure(OctorateInventoryErrorCodes.ChannelConnectionNotFound, OctorateInventoryImportStatus.NeedsAttention, false);
            await StopChannelAsync(channel, why, ct);
            return;
        }

        if (firstPass || imported > 0)
        {
            channel.RoomsImportedAt ??= Now();
            Audit("rooms-imported", orgId, batchId, channel.ChannelCode, imported, null);
        }

        // The channel waits for the mapping, unless a command after it has already taken it further: that one owns the state.
        if (accommodations.Keys.Except(channel.Items.Select(i => i.OctorateAccommodationId)).Any())
            SetStatus(channel, OctorateInventoryImportStatus.NeedsAttention, OctorateInventoryErrorCodes.ChannelConnectionNotFound);
        else if (!channel.Items.Any(i => i.OctorateReservationsImportedAt is not null)
            || channel.ErrorCode == OctorateInventoryErrorCodes.ChannelConnectionNotFound)
            SetStatus(channel, OctorateInventoryImportStatus.AwaitingMapping, null);

        channel.UpdatedAt = Now();
        await db.SaveChangesAsync(ct);
    }

    public async Task<ExistingInventoryBatchView> ContinueAsync(
        ExistingInventoryCaller caller,
        Guid batchId,
        IReadOnlyCollection<string>? leaveForLater,
        CancellationToken ct,
        IReadOnlyCollection<string>? retryUnknown = null)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var orgId = caller.OrgId;
        var batch = await LoadBatchAsync(orgId, batchId, ct);
        await AuthorizeAsync(caller, batch, ct);

        var confirmed = await RequireAccommodationsAsync(batch, ct);
        foreach (var channel in Ordered(batch).Where(c => c.RoomsImportedAt is not null && !HasVerifiedAccess(c)))
        {
            if (await SyncAccessAsync(orgId, channel, verifyIfDue: true, ct))
                await db.SaveChangesAsync(ct);
        }
        var leaveNow = NormalizeIds(leaveForLater);
        var retry = NormalizeIds(retryUnknown);
        var channels = Ordered(batch).Where(c => HasVerifiedAccess(c) && c.RoomsImportedAt is not null).ToList();
        if (channels.Count == 0)
            throw new DomainConflictException("existing_inventory_not_ready", "ExistingInventoryNotReady");

        // The decision about every listing the caller sees, before anything is written or asked of Octorate: every one is confirmed, rejected,
        // out of the batch or left for later, or the command is refused. A listing of a property the caller does not reach is none of its
        // business: it is not decided, not left for later, not declared and not touched.
        var rows = await RowsAsync(orgId, ct);
        var scope = new BatchScope(await IntentsAsync(orgId, ct), ScopeIds(batch));
        var audience = await AudienceAsync(caller, rows, ct);
        var plan = new Dictionary<Guid, ItemPlan>();
        var pending = 0;
        foreach (var channel in channels)
        {
            foreach (var (item, row, decision) in Decisions(channel.Items, rows, leaveNow, scope, audience))
            {
                if (!confirmed.TryGetValue(item.OctorateAccommodationId, out var propertyId)
                    || (decision == ItemDecision.Eligible && propertyId != row?.Property?.Id))
                    continue;
                plan[item.Id] = new ItemPlan(decision, row?.Property?.Id);
                if (decision == ItemDecision.Pending)
                    pending++;
            }
        }

        if (pending > 0)
        {
            throw new DomainConflictException("existing_inventory_mapping_pending", "ExistingInventoryMappingPending", pending)
            {
                Extensions = new Dictionary<string, object?> { ["pending"] = pending },
            };
        }

        // The decisions are saved: what was left for later is remembered, what was decided since is no longer left.
        var now = Now();
        foreach (var item in channels.SelectMany(c => c.Items).Where(i => plan.ContainsKey(i.Id)))
        {
            var decision = plan[item.Id].Decision;
            if (decision == ItemDecision.LeftForLater && item.LeftForLaterAt is null)
            {
                item.LeftForLaterAt = now;
                item.LeftForLaterByUserId = Cut(caller.UserId, OctorateInventoryImportItem.UserIdMaxLength);
                item.UpdatedAt = now;
            }
            else if (decision != ItemDecision.LeftForLater && item.LeftForLaterAt is not null)
            {
                item.LeftForLaterAt = null;
                item.LeftForLaterByUserId = null;
                item.UpdatedAt = now;
            }
        }

        await db.SaveChangesAsync(ct);

        var undeclared = plan.Values
            .Where(p => p.Decision == ItemDecision.Eligible && p.PropertyId is { } id && !scope.Intents.ContainsKey(id))
            .Select(p => p.PropertyId!.Value)
            .Distinct()
            .ToList();
        await DeclareImportedAsync(caller, undeclared, ct);

        var channelIds = channels.Select(c => (c.Id, c.ChannelCode)).ToList();
        foreach (var (channelId, code) in channelIds)
        {
            await using var channelLock = await TryLockAsync(orgId, code, ct);
            if (channelLock is null)
            {
                logger.LogInformation("Existing inventory of org {OrgId}, channel {ChannelCode}: another command is working on it", orgId, code);
                continue;
            }

            await ContinueChannelAsync(orgId, batchId, channelId, plan, retry, confirmed.Keys, ct);
        }

        await RefreshBatchStatusAsync(orgId, batchId, ct);
        return await ViewAsync(caller, batchId, ct);
    }

    private async Task ContinueChannelAsync(
        Guid orgId,
        Guid batchId,
        Guid channelId,
        IReadOnlyDictionary<Guid, ItemPlan> plan,
        IReadOnlySet<string> retry,
        IEnumerable<string> accommodations,
        CancellationToken ct)
    {
        var failures = new List<Failure>();
        Failure? stop = null;

        var channel = await LoadChannelAsync(orgId, channelId, ct);
        var eligible = EligibleItems(channel, plan);
        var pending = eligible.Where(i => i.ConnectedAt is null).GroupBy(i => i.OctorateAccommodationId);
        var excluded = new HashSet<Guid>();
        try
        {
            using var accountScope = orgScope.Use(orgId);
            foreach (var group in pending)
            {
                var connections = await client.ListConnectionsAsync(group.Key, ct);
                var active = connections.Where(c => c.PortalCode == channel.ChannelCode && c.IsConnected)
                    .Select(c => c.ConnectionId).ToHashSet(StringComparer.Ordinal);
                foreach (var item in group.Where(i => !active.Contains(i.OctorateConnectionId)))
                {
                    excluded.Add(item.Id);
                    item.ErrorCode ??= OctorateInventoryErrorCodes.ChannelConnectionNotFound;
                    failures.Add(new Failure(item.ErrorCode, OctorateInventoryImportStatus.NeedsAttention, false));
                }
            }
        }
        catch (OctorateException ex)
        {
            await StopChannelAsync(channel, Classify(ex), ct);
            return;
        }

        if (excluded.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            plan = plan.Where(pair => !excluded.Contains(pair.Key)).ToDictionary();
            eligible = EligibleItems(channel, plan);
        }

        var reservationItems = eligible.Where(i => i.ReservationsImportedAt is null && i.OctorateReservationsImportedAt is null).ToList();
        if (eligible.Any(i => i.ReservationsImportedAt is null))
        {
            SetStatus(channel, OctorateInventoryImportStatus.ImportingReservations, null);
            await db.SaveChangesAsync(ct);
        }

        foreach (var item in reservationItems)
        {
            var failure = await DoD6Async(orgId, channel, item, OctorateD6Operation.ImportReservations, retry.Contains(item.OctorateAccommodationId), ct);
            if (failure is null)
                continue;

            failures.Add(failure);
            if (failure.StopsChannel)
            {
                stop = failure;
                break;
            }
        }

        if (stop is null)
        {
            var toImport = EligibleItems(channel, plan)
                .Where(i => i.OctorateReservationsImportedAt is not null && i.ReservationsImportedAt is null)
                .Select(i => (ItemId: i.Id, PropertyId: plan[i.Id].PropertyId))
                .Where(x => x.PropertyId is not null)
                .ToList();
            var outcomes = new Dictionary<Guid, BookingOutcome>();
            if (toImport.Count > 0)
            {
                await db.SaveChangesAsync(ct);
                foreach (var propertyId in toImport.Select(x => x.PropertyId!.Value).Distinct().ToList())
                {
                    var outcome = await ImportBookingsAsync(orgId, propertyId, ct);
                    outcomes[propertyId] = outcome;
                    if (outcome.Failure is { StopsChannel: true })
                    {
                        stop = outcome.Failure;
                        break;
                    }
                }

                db.ChangeTracker.Clear();
                channel = await LoadChannelAsync(orgId, channelId, ct);
                var now = Now();
                foreach (var (itemId, propertyId) in toImport)
                {
                    if (!outcomes.TryGetValue(propertyId!.Value, out var outcome))
                        continue;

                    var item = channel.Items.First(i => i.Id == itemId);
                    if (outcome.Failure is null)
                    {
                        item.ReservationsImportedAt = now;
                        item.ErrorCode = null;
                    }
                    else
                    {
                        item.ErrorCode = outcome.Failure.Code;
                        failures.Add(outcome.Failure);
                    }

                    item.UpdatedAt = now;
                }

                await db.SaveChangesAsync(ct);
            }
        }

        if (stop is null)
        {
            channel = await LoadChannelAsync(orgId, channelId, ct);
            var calendarItems = EligibleItems(channel, plan).Where(i => i.ReservationsImportedAt is not null && i.CalendarImportedAt is null).ToList();
            if (calendarItems.Count > 0)
            {
                SetStatus(channel, OctorateInventoryImportStatus.ImportingCalendar, null);
                await db.SaveChangesAsync(ct);
                foreach (var item in calendarItems)
                {
                    var failure = await DoD6Async(orgId, channel, item, OctorateD6Operation.ImportCalendar, retry.Contains(item.OctorateAccommodationId), ct);
                    if (failure is null)
                        continue;

                    failures.Add(failure);
                    if (failure.StopsChannel)
                    {
                        stop = failure;
                        break;
                    }
                }
            }
        }

        if (stop is null)
        {
            channel = await LoadChannelAsync(orgId, channelId, ct);
            var connectItems = EligibleItems(channel, plan).Where(i => i.CalendarImportedAt is not null && i.ConnectedAt is null).ToList();
            if (connectItems.Count > 0)
            {
                SetStatus(channel, OctorateInventoryImportStatus.MarkingConnected, null);
                await db.SaveChangesAsync(ct);
                foreach (var item in connectItems)
                {
                    var failure = await DoD6Async(orgId, channel, item, OctorateD6Operation.MarkConnected, retry.Contains(item.OctorateAccommodationId), ct);
                    if (failure is null)
                        continue;

                    failures.Add(failure);
                    if (failure.StopsChannel)
                    {
                        stop = failure;
                        break;
                    }
                }
            }
        }

        channel = await LoadChannelAsync(orgId, channelId, ct);
        if (stop is not null)
        {
            await StopChannelAsync(channel, stop, ct);
            return;
        }

        var roomsMissing = channel.Items
            .Where(i => i.ErrorCode is not null && plan.TryGetValue(i.Id, out var p) && p.Decision == ItemDecision.NotImported)
            .ToList();
        failures.AddRange(roomsMissing.Select(i => new Failure(i.ErrorCode!, OctorateInventoryImportStatus.NeedsAttention, false)));

        if (accommodations.Except(channel.Items.Select(i => i.OctorateAccommodationId)).Any())
            failures.Add(new Failure(OctorateInventoryErrorCodes.ChannelConnectionNotFound, OctorateInventoryImportStatus.NeedsAttention, false));

        var open = EligibleItems(channel, plan).Where(i => i.ConnectedAt is null).ToList();
        if (open.Count > 0 || failures.Count > 0)
        {
            await StopChannelAsync(channel, WorstOf(failures), ct);
            return;
        }

        var done = Now();
        channel.CompletedAt ??= done;
        SetStatus(channel, OctorateInventoryImportStatus.Completed, null);
        await db.SaveChangesAsync(ct);
        Audit("channel-completed", orgId, batchId, channel.ChannelCode, channel.Items.Count(i => i.ConnectedAt is not null), null);
    }

    private async Task<BookingOutcome> ImportBookingsAsync(Guid orgId, Guid propertyId, CancellationToken ct)
    {
        ImportResult result;
        try
        {
            using (orgScope.Use(orgId))
                result = await bookings.ImportAllAsync(propertyId, ct);
        }
        catch (OctorateException ex)
        {
            return new BookingOutcome(Classify(ex));
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        return result.Outcome switch
        {
            ImportOutcome.Completed => new BookingOutcome(null),
            ImportOutcome.RoomNotChosen => new BookingOutcome(new Failure(OctorateInventoryErrorCodes.RoomNotChosen, OctorateInventoryImportStatus.NeedsAttention, false)),
            ImportOutcome.NotMapped => new BookingOutcome(new Failure(OctorateInventoryErrorCodes.MappingNotConfirmed, OctorateInventoryImportStatus.NeedsAttention, false)),
            _ => new BookingOutcome(new Failure(OctorateInventoryErrorCodes.ReservationImportIncomplete, OctorateInventoryImportStatus.NeedsAttention, false)),
        };
    }

    /// <summary>
    /// Asks Octorate for one operation of the D6 sequence on one connection, and writes the stamp: <c>null</c> when it is done (or was done
    /// for the same connection by an earlier batch), otherwise why it is not. An operation not verified for the channel is not called, and
    /// neither is one whose earlier attempt left a result nobody knows, unless <paramref name="resume"/> says a person asked for it again.
    /// </summary>
    /// <remarks>
    /// <b>At most once.</b> The item is marked <c>d6_result_unknown</c> and saved BEFORE the call leaves, and the answer replaces the mark (the
    /// stamp, or the code of a refusal that tells the operation did not run). So a request that is closed, a crash or a failed save between
    /// the call and the stamp leave a code that stops the next command, never an item that looks untouched. What Octorate answered is saved
    /// without the token of the request: the call is done whether or not the request is still there.
    /// </remarks>
    private async Task<Failure?> DoD6Async(
        Guid orgId,
        OctorateInventoryImportChannel channel,
        OctorateInventoryImportItem item,
        OctorateD6Operation operation,
        bool resume,
        CancellationToken ct)
    {
        if (await InheritAsync(orgId, item, operation, ct))
        {
            item.ErrorCode = null;
            item.UpdatedAt = Now();
            await db.SaveChangesAsync(ct);
            return null;
        }

        if (item.ErrorCode == OctorateInventoryErrorCodes.D6ResultUnknown && !resume)
            return new Failure(OctorateInventoryErrorCodes.D6ResultUnknown, OctorateInventoryImportStatus.NeedsAttention, false);

        if (!Settings.IsVerified(channel.ChannelCode, operation))
        {
            // Never a success that Octorate did not confirm: the step stays guided until the pilot has verified it for this channel. A result
            // that is still unknown keeps its code.
            if (item.ErrorCode != OctorateInventoryErrorCodes.D6ResultUnknown)
            {
                item.ErrorCode = OctorateInventoryErrorCodes.D6OperationUnverified;
                item.UpdatedAt = Now();
                await db.SaveChangesAsync(ct);
            }

            return new Failure(OctorateInventoryErrorCodes.D6OperationUnverified, OctorateInventoryImportStatus.NeedsAttention, false);
        }

        item.ErrorCode = OctorateInventoryErrorCodes.D6ResultUnknown;
        item.UpdatedAt = Now();
        await db.SaveChangesAsync(ct);

        OctorateConnectionActionResult result;
        try
        {
            using (orgScope.Use(orgId))
            {
                result = operation switch
                {
                    OctorateD6Operation.ImportRooms => await client.ImportRoomsAsync(item.OctorateAccommodationId, item.OctorateConnectionId, ct),
                    OctorateD6Operation.ImportReservations => await client.ImportReservationsAsync(item.OctorateAccommodationId, item.OctorateConnectionId, ct),
                    OctorateD6Operation.ImportCalendar => await client.ImportCalendarAsync(item.OctorateAccommodationId, item.OctorateConnectionId, ct),
                    OctorateD6Operation.MarkConnected => await client.MarkConnectedAsync(item.OctorateAccommodationId, item.OctorateConnectionId, ct),
                    _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, "Not an operation of the D6 sequence."),
                };
            }
        }
        catch (OctorateException ex)
        {
            var failure = Classify(ex);
            item.ErrorCode = failure.Code;
            item.UpdatedAt = Now();
            await db.SaveChangesAsync(CancellationToken.None);
            logger.LogWarning(
                "Existing inventory of org {OrgId}, channel {ChannelCode}, connection {ConnectionId}: {Operation} did not complete ({Error})",
                orgId, channel.ChannelCode, item.OctorateConnectionId, operation, failure.Code);
            return failure;
        }

        var now = Now();
        switch (operation)
        {
            case OctorateD6Operation.ImportRooms:
                item.RoomsImportedAt = now;
                item.RoomCount = result.Mappings.Count;
                break;
            case OctorateD6Operation.ImportReservations:
                item.OctorateReservationsImportedAt = now;
                break;
            case OctorateD6Operation.ImportCalendar:
                item.CalendarImportedAt = now;
                break;
            case OctorateD6Operation.MarkConnected:
                item.ConnectedAt = now;
                break;
        }

        item.ErrorCode = null;
        item.UpdatedAt = now;
        await db.SaveChangesAsync(CancellationToken.None);
        return null;
    }

    /// <summary>
    /// True (and the stamp copied) when another item of the org for the same Octorate connection already has the stamp of the operation: the
    /// same external item is never imported or marked twice, also across batches.
    /// </summary>
    private async Task<bool> InheritAsync(Guid orgId, OctorateInventoryImportItem item, OctorateD6Operation operation, CancellationToken ct)
    {
        var siblings = await db.OctorateInventoryImportItems
            .AsNoTracking()
            .Where(i => i.OrgId == orgId && i.OctorateAccommodationId == item.OctorateAccommodationId
                && i.OctorateConnectionId == item.OctorateConnectionId && i.Id != item.Id)
            .ToListAsync(ct);
        if (siblings.Count == 0)
            return false;

        switch (operation)
        {
            case OctorateD6Operation.ImportRooms:
                var rooms = siblings.Where(s => s.RoomsImportedAt is not null).OrderBy(s => s.RoomsImportedAt).FirstOrDefault();
                if (rooms is null)
                    return false;

                item.RoomsImportedAt = rooms.RoomsImportedAt;
                item.RoomCount = rooms.RoomCount;
                return true;
            case OctorateD6Operation.ImportReservations:
                var reservations = siblings.Where(s => s.OctorateReservationsImportedAt is not null).Select(s => s.OctorateReservationsImportedAt).Min();
                if (reservations is null)
                    return false;

                item.OctorateReservationsImportedAt = reservations;
                return true;
            case OctorateD6Operation.ImportCalendar:
                var calendar = siblings.Where(s => s.CalendarImportedAt is not null).Select(s => s.CalendarImportedAt).Min();
                if (calendar is null)
                    return false;

                item.CalendarImportedAt = calendar;
                return true;
            case OctorateD6Operation.MarkConnected:
                var connected = siblings.Where(s => s.ConnectedAt is not null).Select(s => s.ConnectedAt).Min();
                if (connected is null)
                    return false;

                item.ConnectedAt = connected;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Creates the items of the connections the channel does not hold yet, except those the person never meant for this import: a listing it
    /// rejected, one confirmed to a property that is declared in another scenario or is outside the scope of the batch, and one the caller
    /// does not see (<see cref="Covers"/>). The stamps an earlier batch wrote for the same connection are taken just before an operation
    /// would be asked (<see cref="InheritAsync"/>).
    /// </summary>
    private async Task AddItemsAsync(
        OctorateInventoryImportBatch batch,
        OctorateInventoryImportChannel channel,
        IReadOnlyList<OctorateConnectionSummary> found,
        IReadOnlyDictionary<string, ChannelMappingRow> rows,
        BatchScope scope,
        Audience audience,
        CancellationToken ct)
    {
        var known = channel.Items.Select(i => i.OctorateConnectionId).ToHashSet(StringComparer.Ordinal);
        var added = found.Where(c => !known.Contains(c.Id) && Covers(c.AccommodationId, rows, scope, audience)).ToList();
        if (added.Count == 0)
            return;

        var now = Now();
        foreach (var connection in added)
        {
            var item = new OctorateInventoryImportItem
            {
                OrgId = batch.OrgId,
                ChannelId = channel.Id,
                OctorateAccommodationId = connection.AccommodationId,
                OctorateConnectionId = connection.Id,
                CreatedAt = now,
                UpdatedAt = now,
            };

            db.OctorateInventoryImportItems.Add(item);
            if (!channel.Items.Contains(item))
                channel.Items.Add(item);
        }

        channel.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    private static bool Covers(string accommodationId, IReadOnlyDictionary<string, ChannelMappingRow> rows, BatchScope scope, Audience audience)
    {
        if (!rows.TryGetValue(accommodationId, out var row))
            return false;

        var probe = new OctorateInventoryImportItem { OctorateAccommodationId = accommodationId };
        return audience.Sees(row) && Decide(probe, row, NoIds, scope) == ItemDecision.Eligible;
    }

    private static List<(OctorateInventoryImportItem Item, ChannelMappingRow? Row, ItemDecision Decision)> Decisions(
        IEnumerable<OctorateInventoryImportItem> items,
        IReadOnlyDictionary<string, ChannelMappingRow> rows,
        IReadOnlySet<string> leaveNow,
        BatchScope scope,
        Audience audience)
    {
        var decided = new List<(OctorateInventoryImportItem Item, ChannelMappingRow? Row, ItemDecision Decision)>();
        foreach (var item in items)
        {
            rows.TryGetValue(item.OctorateAccommodationId, out var row);
            if (!audience.Sees(row))
                continue;

            var decision = Decide(item, row, leaveNow, scope);

            if (item.RoomsImportedAt is null && decision is (ItemDecision.Eligible or ItemDecision.Pending))
                decision = ItemDecision.NotImported;

            decided.Add((item, row, decision));
        }

        return decided;
    }

    private static ItemDecision Decide(OctorateInventoryImportItem item, ChannelMappingRow? row, IReadOnlySet<string> leaveNow, BatchScope scope)
    {
        if (row is not null)
        {
            if (row.Status == OctorateMappingStatus.Rejected)
                return ItemDecision.Rejected;

            if (row.Status == OctorateMappingStatus.Confirmed && row.Property is { } property)
                return InScope(property.Id, scope) ? ItemDecision.Eligible : ItemDecision.OutOfScope;
        }

        return item.LeftForLaterAt is not null || leaveNow.Contains(item.OctorateAccommodationId)
            ? ItemDecision.LeftForLater
            : ItemDecision.Pending;
    }

    /// <summary>
    /// Existing batches may predate inventory declarations. Their saved property selection still applies.
    /// </summary>
    private static bool InScope(Guid propertyId, BatchScope scope)
    {
        return scope.PropertyIds.Contains(propertyId)
            && (!scope.Intents.TryGetValue(propertyId, out var scenario) || scenario == OctorateInventoryScenario.OnOtas);
    }

    private static List<OctorateInventoryImportItem> EligibleItems(OctorateInventoryImportChannel channel, IReadOnlyDictionary<Guid, ItemPlan> plan) =>
        channel.Items
            .Where(i => plan.TryGetValue(i.Id, out var p) && p.Decision == ItemDecision.Eligible)
            .OrderBy(i => i.OctorateAccommodationId, StringComparer.Ordinal)
            .ThenBy(i => i.OctorateConnectionId, StringComparer.Ordinal)
            .ToList();

    public async Task<IReadOnlyList<InventoryIntentView>> SetIntentsAsync(
        ExistingInventoryCaller caller,
        IReadOnlyCollection<InventoryIntentAssignment> assignments,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(assignments);
        if (assignments.Count is 0 or > MaxAssignmentsPerRequest)
            throw new DomainRuleException("inventory_intent_assignments_invalid", "InventoryIntentAssignmentsInvalid", MaxAssignmentsPerRequest);

        var reach = await ReachAsync(caller, ct);
        var shaped = new List<(Guid? PropertyId, OctorateInventoryScenario Scenario, string? Group)>();
        foreach (var assignment in assignments)
        {
            if (!Enum.IsDefined(assignment.Scenario))
                throw new DomainRuleException("inventory_scenario_invalid", "InventoryScenarioInvalid");

            var group = Cut(assignment.Group, OctorateInventoryIntent.WizardBatchMaxLength);
            if (assignment.PropertyId is null)
            {
                if (group is null)
                    throw new DomainRuleException("inventory_group_required", "InventoryGroupRequired");

                if (!reach.IsOrgWide)
                    throw new DomainForbiddenException("existing_inventory_needs_whole_org", "ExistingInventoryNeedsWholeOrg");
            }

            shaped.Add((assignment.PropertyId, assignment.Scenario, group));
        }

        if (shaped.Where(a => a.PropertyId is not null).GroupBy(a => a.PropertyId).Any(g => g.Count() > 1)
            || shaped.Where(a => a.PropertyId is null).GroupBy(a => a.Group, StringComparer.Ordinal).Any(g => g.Count() > 1))
        {
            throw new DomainRuleException("inventory_intent_duplicate", "InventoryIntentDuplicate");
        }

        var ids = shaped.Where(a => a.PropertyId is not null).Select(a => a.PropertyId!.Value).ToList();
        if (ids.Count > 0 && !await CanReachPropertiesAsync(caller, ids, ct))
            throw PropertyNotFound();

        var now = Now();
        var existing = await db.OctorateInventoryIntents.Where(i => i.OrgId == caller.OrgId).ToListAsync(ct);
        var touched = new List<OctorateInventoryIntent>();
        foreach (var (propertyId, scenario, group) in shaped)
        {
            var row = propertyId is { } id
                ? existing.FirstOrDefault(i => i.PropertyId == id)
                : existing.FirstOrDefault(i => i.PropertyId is null && string.Equals(i.WizardBatch, group, StringComparison.Ordinal));

            if (scenario == OctorateInventoryScenario.NewInventory
                && row?.Scenario != OctorateInventoryScenario.NewInventory
                && propertyId is { } changing
                && await HasImportEvidenceAsync(caller.OrgId, changing, ct))
            {
                throw new DomainConflictException("inventory_intent_change_refused", "InventoryIntentChangeRefused");
            }

            if (row is null)
            {
                row = new OctorateInventoryIntent
                {
                    OrgId = caller.OrgId,
                    PropertyId = propertyId,
                    Scenario = scenario,
                    WizardBatch = group,
                    ActorUserId = Cut(caller.UserId, OctorateInventoryIntent.UserIdMaxLength) ?? caller.UserId,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                db.OctorateInventoryIntents.Add(row);
            }
            else
            {
                row.Scenario = scenario;
                row.WizardBatch = group;
                row.ActorUserId = Cut(caller.UserId, OctorateInventoryIntent.UserIdMaxLength) ?? caller.UserId;
                row.UpdatedAt = now;
            }

            touched.Add(row);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (OrgTeamAccess.IsUniqueViolation(ex))
        {
            throw IntentConflict();
        }

        return [.. touched.Select(i => new InventoryIntentView(i.PropertyId, i.Scenario, i.WizardBatch, i.UpdatedAt))];
    }

    public async Task<IReadOnlyList<InventoryIntentView>> ListIntentsAsync(ExistingInventoryCaller caller, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var reach = await ReachAsync(caller, ct);
        var rows = await db.OctorateInventoryIntents.AsNoTracking().Where(i => i.OrgId == caller.OrgId).ToListAsync(ct);
        if (!reach.IsOrgWide)
        {
            var ids = rows.Where(i => i.PropertyId is not null).Select(i => i.PropertyId!.Value).Distinct().ToList();
            var reachable = new HashSet<Guid>();
            foreach (var id in ids)
            {
                if (await CanReachPropertiesAsync(caller, [id], ct))
                    reachable.Add(id);
            }

            rows = [.. rows.Where(i => i.PropertyId is { } id && reachable.Contains(id))];
        }

        return
        [
            .. rows
                .OrderBy(i => i.WizardBatch, StringComparer.Ordinal)
                .ThenBy(i => i.PropertyId)
                .Select(i => new InventoryIntentView(i.PropertyId, i.Scenario, i.WizardBatch, i.UpdatedAt)),
        ];
    }

    private async Task<bool> HasImportEvidenceAsync(Guid orgId, Guid propertyId, CancellationToken ct)
    {
        if (await db.OctorateListingMappings.AsNoTracking().AnyAsync(
                m => m.OrgId == orgId
                     && m.PropertyId == propertyId
                     && (m.Status == OctorateMappingStatus.Proposed || m.Status == OctorateMappingStatus.Confirmed),
                ct))
        {
            return true;
        }

        var batches = await db.OctorateInventoryImportBatches.AsNoTracking()
            .Where(b => b.OrgId == orgId)
            .Select(b => b.ScopePropertyIdsJson)
            .ToListAsync(ct);
        return batches.Any(json => ParseIds(json).Contains(propertyId));
    }

    private async Task DeclareOnOtasAsync(
        ExistingInventoryCaller caller,
        IReadOnlyCollection<Guid> propertyIds,
        bool overwrite,
        DateTime now,
        CancellationToken ct)
    {
        if (propertyIds.Count == 0)
            return;

        var existing = (await db.OctorateInventoryIntents.Where(i => i.OrgId == caller.OrgId && i.PropertyId != null).ToListAsync(ct))
            .Where(i => propertyIds.Contains(i.PropertyId!.Value))
            .ToDictionary(i => i.PropertyId!.Value);
        foreach (var id in propertyIds)
        {
            if (existing.TryGetValue(id, out var row))
            {
                if (overwrite && row.Scenario != OctorateInventoryScenario.OnOtas)
                {
                    row.Scenario = OctorateInventoryScenario.OnOtas;
                    row.ActorUserId = Cut(caller.UserId, OctorateInventoryIntent.UserIdMaxLength) ?? caller.UserId;
                    row.UpdatedAt = now;
                }

                continue;
            }

            db.OctorateInventoryIntents.Add(new OctorateInventoryIntent
            {
                OrgId = caller.OrgId,
                PropertyId = id,
                Scenario = OctorateInventoryScenario.OnOtas,
                ActorUserId = Cut(caller.UserId, OctorateInventoryIntent.UserIdMaxLength) ?? caller.UserId,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
    }

    private async Task DeclareImportedAsync(ExistingInventoryCaller caller, IReadOnlyCollection<Guid> propertyIds, CancellationToken ct)
    {
        var reachable = await ReachableAsync(caller, propertyIds, ct);
        var declarable = propertyIds.Where(reachable.Contains).ToList();
        if (declarable.Count == 0)
            return;

        await DeclareOnOtasAsync(caller, declarable, overwrite: false, Now(), ct);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (OrgTeamAccess.IsUniqueViolation(ex, OctorateInventoryIntent.PropertyIndexName))
        {
            foreach (var entry in db.ChangeTracker.Entries<OctorateInventoryIntent>().Where(e => e.State == EntityState.Added).ToList())
                entry.State = EntityState.Detached;
        }
    }

    private async Task<HostScope> ReachAsync(ExistingInventoryCaller caller, CancellationToken ct) =>
        await hostScopeResolver.ResolveAsync(caller.UserId, caller.TokenRoles ?? NoTokenRoles, caller.OrgId, ct)
        ?? throw new DomainForbiddenException("no_org_context", "NoOrganizationContext");

    /// <summary>
    /// The batch is within the reach of the caller: the whole inventory needs the whole org, and the properties of the batch must be the ones
    /// the caller reaches. Otherwise it is the same 404 as a batch that does not exist.
    /// </summary>
    private async Task AuthorizeAsync(ExistingInventoryCaller caller, OctorateInventoryImportBatch batch, CancellationToken ct)
    {
        var reach = await ReachAsync(caller, ct);
        if (reach.IsOrgWide)
            return;

        var ids = PropertyIdsOf(batch);
        if (batch.ScopeKind == OctorateInventoryScopeKind.AllInventory || ids.Count == 0 || !await CanReachPropertiesAsync(caller, ids, ct))
            throw BatchNotFound();
    }

    private Task<List<Guid>> ResolveScopeAsync(ExistingInventoryCaller caller, HostScope reach, ExistingInventoryScope scope, CancellationToken ct)
    {
        switch (scope.Kind)
        {
            case OctorateInventoryScopeKind.AllInventory:
                if (!reach.IsOrgWide)
                    throw new DomainForbiddenException("existing_inventory_needs_whole_org", "ExistingInventoryNeedsWholeOrg");

                return Task.FromResult(new List<Guid>());

            case OctorateInventoryScopeKind.Properties:
                return ResolvePropertiesScopeAsync(caller, scope, ct);

            case OctorateInventoryScopeKind.Group:
                return ResolveGroupScopeAsync(caller, reach, scope, ct);

            default:
                throw new DomainRuleException("existing_inventory_scope_invalid", "ExistingInventoryScopeInvalid");
        }
    }

    /// <summary>The properties the caller named: each one of its org and within its reach (404 otherwise).</summary>
    private async Task<List<Guid>> ResolvePropertiesScopeAsync(ExistingInventoryCaller caller, ExistingInventoryScope scope, CancellationToken ct)
    {
        var ids = (scope.PropertyIds ?? []).Distinct().ToList();
        if (ids.Count is 0 or > MaxAssignmentsPerRequest)
            throw new DomainRuleException("existing_inventory_scope_invalid", "ExistingInventoryScopeInvalid");

        if (!await CanReachPropertiesAsync(caller, ids, ct))
            throw PropertyNotFound();

        return ids;
    }

    private async Task<List<Guid>> ResolveGroupScopeAsync(ExistingInventoryCaller caller, HostScope reach, ExistingInventoryScope scope, CancellationToken ct)
    {
        var group = Cut(scope.Group, OctorateInventoryIntent.WizardBatchMaxLength)
                    ?? throw new DomainRuleException("existing_inventory_scope_invalid", "ExistingInventoryScopeInvalid");
        var members = await db.OctorateInventoryIntents.AsNoTracking()
            .Where(i => i.OrgId == caller.OrgId && i.WizardBatch == group)
            .ToListAsync(ct);
        if (members.Count == 0)
        {
            throw new NotFoundException("Inventory group not found.")
            {
                Code = "existing_inventory_group_not_found",
                MessageKey = "ExistingInventoryGroupNotFound",
            };
        }

        if (members.Any(m => m.Scenario != OctorateInventoryScenario.OnOtas))
            throw new DomainConflictException("existing_inventory_group_scenario_mismatch", "ExistingInventoryGroupScenarioMismatch");

        if (members.Any(m => m.PropertyId is null) && !reach.IsOrgWide)
            throw new DomainForbiddenException("existing_inventory_needs_whole_org", "ExistingInventoryNeedsWholeOrg");

        var ids = members.Where(m => m.PropertyId is not null).Select(m => m.PropertyId!.Value).Distinct().ToList();
        if (ids.Count > 0 && !await CanReachPropertiesAsync(caller, ids, ct))
            throw PropertyNotFound();

        return ids;
    }

    private async Task<bool> CanReachPropertiesAsync(ExistingInventoryCaller caller, IReadOnlyCollection<Guid> propertyIds, CancellationToken ct)
    {
        var ids = propertyIds.Distinct().ToList();
        var rows = await db.Properties
            .AsNoTracking()
            .Where(p => p.OrgId == caller.OrgId && ids.Contains(p.Id))
            .Select(p => new { p.Id, p.OwnerId })
            .ToListAsync(ct);
        if (rows.Count != ids.Count)
            return false;

        foreach (var row in rows)
        {
            if (!await hostScopeResolver.CanReachPropertyAsync(caller.UserId, caller.TokenRoles ?? NoTokenRoles, caller.OrgId, row.Id, row.OwnerId, ct))
                return false;
        }

        return true;
    }

    private async Task<IReadOnlySet<Guid>> ReachableAsync(ExistingInventoryCaller caller, IReadOnlyCollection<Guid> propertyIds, CancellationToken ct)
    {
        var reachable = new HashSet<Guid>();
        var ids = propertyIds.Distinct().ToList();
        if (ids.Count == 0)
            return reachable;

        var rows = await db.Properties
            .AsNoTracking()
            .Where(p => p.OrgId == caller.OrgId && ids.Contains(p.Id))
            .Select(p => new { p.Id, p.OwnerId })
            .ToListAsync(ct);
        foreach (var row in rows)
        {
            if (await hostScopeResolver.CanReachPropertyAsync(caller.UserId, caller.TokenRoles ?? NoTokenRoles, caller.OrgId, row.Id, row.OwnerId, ct))
                reachable.Add(row.Id);
        }

        return reachable;
    }

    private async Task<List<string>> ValidChannelsAsync(IReadOnlyCollection<string> channelCodes, CancellationToken ct)
    {
        var codes = channelCodes
            .Select(c => c?.Trim())
            .Where(c => !string.IsNullOrEmpty(c))
            .Select(c => c!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        if (codes.Count == 0)
            throw new DomainRuleException("existing_inventory_channels_required", "ExistingInventoryChannelsRequired");

        if (codes.Count > MaxChannelsPerBatch)
            throw new DomainRuleException("existing_inventory_too_many_channels", "ExistingInventoryTooManyChannels", MaxChannelsPerBatch);

        var listed = await db.MarketplacePortals
            .AsNoTracking()
            .Where(p => codes.Contains(p.PortalCode) && p.IsListed && p.Enabled && p.Category == MarketplacePortalCategory.Ota)
            .Select(p => p.PortalCode)
            .ToListAsync(ct);
        var unsupported = codes
            .Where(c => c.Length > OctorateInventoryImportChannel.ChannelCodeMaxLength || !listed.Contains(c, StringComparer.Ordinal))
            .ToList();
        if (unsupported.Count > 0)
        {
            throw new DomainRuleException("existing_inventory_channel_not_supported", "ExistingInventoryChannelNotSupported")
            {
                Extensions = new Dictionary<string, object?> { ["channels"] = unsupported },
            };
        }

        return codes;
    }

    private async Task<OctorateInventoryImportBatch> LoadBatchAsync(Guid orgId, Guid batchId, CancellationToken ct) =>
        await db.OctorateInventoryImportBatches
            .Include(b => b.Channels)
            .ThenInclude(c => c.Items)
            .FirstOrDefaultAsync(b => b.OrgId == orgId && b.Id == batchId, ct)
        ?? throw BatchNotFound();

    private async Task<OctorateInventoryImportChannel> LoadChannelAsync(Guid orgId, Guid channelId, CancellationToken ct) =>
        await db.OctorateInventoryImportChannels
            .Include(c => c.Items)
            .FirstAsync(c => c.OrgId == orgId && c.Id == channelId, ct);

    private async Task<IReadOnlyDictionary<string, ChannelMappingRow>> RowsAsync(Guid orgId, CancellationToken ct)
    {
        var rows = await mappings.ListAsync(orgId, ct);
        var byId = new Dictionary<string, ChannelMappingRow>(StringComparer.Ordinal);
        foreach (var row in rows)
            byId.TryAdd(row.OctorateAccommodationId, row);

        return byId;
    }

    private async Task<IReadOnlyDictionary<Guid, OctorateInventoryScenario>> IntentsAsync(Guid orgId, CancellationToken ct)
    {
        var rows = await db.OctorateInventoryIntents.AsNoTracking()
            .Where(i => i.OrgId == orgId && i.PropertyId != null)
            .Select(i => new { i.PropertyId, i.Scenario })
            .ToListAsync(ct);
        return rows.ToDictionary(i => i.PropertyId!.Value, i => i.Scenario);
    }

    /// <summary>The listings the caller sees: all of them when it reaches the whole org, otherwise only the ones of the properties it reaches.</summary>
    private async Task<Audience> AudienceAsync(ExistingInventoryCaller caller, IReadOnlyDictionary<string, ChannelMappingRow> rows, CancellationToken ct)
    {
        var reach = await ReachAsync(caller, ct);
        if (reach.IsOrgWide)
            return Audience.Everyone;

        var propertyIds = rows.Values
            .SelectMany(row => row.Property is { } property ? new[] { property.Id } : row.Candidates.Select(c => c.Id).ToArray())
            .Distinct()
            .ToList();
        return new Audience(false, await ReachableAsync(caller, propertyIds, ct));
    }

    private async Task<ExistingInventoryBatchView> ViewAsync(ExistingInventoryCaller caller, Guid batchId, CancellationToken ct)
    {
        var orgId = caller.OrgId;
        var batch = await db.OctorateInventoryImportBatches
            .AsNoTracking()
            .Include(b => b.Channels)
            .ThenInclude(c => c.Items)
            .FirstOrDefaultAsync(b => b.OrgId == orgId && b.Id == batchId, ct)
            ?? throw BatchNotFound();

        var hasItems = batch.Channels.Any(c => c.Items.Count > 0);
        var rows = hasItems ? await RowsAsync(orgId, ct) : new Dictionary<string, ChannelMappingRow>(StringComparer.Ordinal);
        var intents = hasItems ? await IntentsAsync(orgId, ct) : new Dictionary<Guid, OctorateInventoryScenario>();
        var scope = new BatchScope(intents, ScopeIds(batch));
        var audience = hasItems ? await AudienceAsync(caller, rows, ct) : Audience.Everyone;
        var allowed = await ConfirmedAccommodationsAsync(db, orgId, ScopeIds(batch), _environment, ct);
        var channels = batch.Channels
            .OrderBy(c => c.ChannelCode, StringComparer.Ordinal)
            .Select(c => ProjectChannel(c, rows, scope, audience, allowed))
            .ToList();
        return new ExistingInventoryBatchView(
            batch.Id,
            batch.ScopeKind,
            batch.ScopeGroup,
            PropertyIdsOf(batch),
            batch.Status,
            batch.ErrorCode,
            batch.CreatedAt,
            batch.UpdatedAt,
            batch.CompletedAt,
            channels);
    }

    private ExistingInventoryChannelView ProjectChannel(
        OctorateInventoryImportChannel channel,
        IReadOnlyDictionary<string, ChannelMappingRow> rows,
        BatchScope scope,
        Audience audience,
        IReadOnlySet<string> allowed)
    {
        var items = channel.Items.Where(i => allowed.Contains(i.OctorateAccommodationId))
            .OrderBy(i => i.OctorateAccommodationId, StringComparer.Ordinal)
            .ThenBy(i => i.OctorateConnectionId, StringComparer.Ordinal);
        var decided = Decisions(items, rows, NoIds, scope, audience);
        var counts = new ExistingInventoryCounts(
            decided.Count,
            decided.Count(d => d.Item.RoomsImportedAt is not null),
            decided.Count(d => d.Decision == ItemDecision.Eligible),
            decided.Count(d => d.Decision == ItemDecision.Pending),
            decided.Count(d => d.Decision == ItemDecision.LeftForLater),
            decided.Count(d => d.Decision == ItemDecision.Rejected),
            decided.Count(d => d.Decision == ItemDecision.OutOfScope),
            decided.Count(d => d.Item.ReservationsImportedAt is not null),
            decided.Count(d => d.Item.CalendarImportedAt is not null),
            decided.Count(d => d.Item.ConnectedAt is not null),
            decided.Count(d => d.Item.ErrorCode is not null));
        var views = decided
            .Select(d => new ExistingInventoryItemView(
                d.Item.OctorateAccommodationId,
                d.Item.OctorateConnectionId,
                d.Row?.Status,
                d.Item.LeftForLaterAt is not null,
                d.Item.RoomsImportedAt is not null,
                d.Item.RoomCount,
                d.Item.ReservationsImportedAt is not null,
                d.Item.CalendarImportedAt is not null,
                d.Item.ConnectedAt is not null,
                d.Item.ErrorCode))
            .ToList();
        var code = channel.ChannelCode;
        return new ExistingInventoryChannelView(
            code,
            channel.Status,
            channel.ErrorCode,
            channel.AccessState,
            channel.AccessCompletedAt,
            channel.RoomsImportedAt,
            channel.CompletedAt,
            counts,
            new ExistingInventoryCapabilities(
                Settings.IsVerified(code, OctorateD6Operation.ImportRooms),
                Settings.IsVerified(code, OctorateD6Operation.ImportReservations),
                Settings.IsVerified(code, OctorateD6Operation.ImportCalendar),
                Settings.IsVerified(code, OctorateD6Operation.MarkConnected)),
            views,
            ParseAccommodationIds(channel.ConnectedAccommodationIdsJson).Where(allowed.Contains).ToList());
    }

    private static bool HasVerifiedAccess(OctorateInventoryImportChannel channel) =>
        channel.AccessCompletedAt is not null && channel.AccessState == ChannelAccessState.Verified && channel.PanelStepId == channel.Id;

    private async Task<bool> SyncAccessAsync(Guid orgId, OctorateInventoryImportChannel channel, bool verifyIfDue, CancellationToken ct)
    {
        if (HasVerifiedAccess(channel))
            return false;

        if (channel.PanelStepId is null && channel.Status == OctorateInventoryImportStatus.Draft)
            return false;

        var snapshot = await handoff.GetAsync(orgId, channel.BatchId, channel.ChannelCode, verifyIfDue, ct);
        return ApplyAccess(channel, snapshot);
    }

    private bool ApplyAccess(OctorateInventoryImportChannel channel, ChannelAccessSnapshot snapshot)
    {
        var changed = false;
        var verified = snapshot.State == ChannelAccessState.Verified && snapshot.StepId == channel.Id;
        if (!verified && (channel.AccessCompletedAt is not null || channel.Status is OctorateInventoryImportStatus.ImportingRooms
            or OctorateInventoryImportStatus.AwaitingMapping or OctorateInventoryImportStatus.ImportingReservations
            or OctorateInventoryImportStatus.ImportingCalendar or OctorateInventoryImportStatus.MarkingConnected))
        {
            channel.AccessCompletedAt = null;
            SetStatus(channel, OctorateInventoryImportStatus.AwaitingChannelAccess, null);
            changed = true;
        }
        if (channel.AccessState != snapshot.State)
        {
            channel.AccessState = snapshot.State;
            changed = true;
        }

        if (snapshot.StepId is { } stepId && channel.PanelStepId != stepId)
        {
            channel.PanelStepId = stepId;
            changed = true;
        }

        var accessError = channel.Status == OctorateInventoryImportStatus.NeedsAttention
                          && channel.ErrorCode == OctorateInventoryErrorCodes.ChannelAccessNotValid;
        if (verified)
        {
            channel.AccessCompletedAt ??= Now();
            if (channel.Status is OctorateInventoryImportStatus.Draft or OctorateInventoryImportStatus.AwaitingChannelAccess || accessError)
                SetStatus(channel, OctorateInventoryImportStatus.ImportingRooms, null);

            changed = true;
        }
        else if (snapshot.State == ChannelAccessState.NotValid)
        {
            if (!accessError)
                SetStatus(channel, OctorateInventoryImportStatus.NeedsAttention, OctorateInventoryErrorCodes.ChannelAccessNotValid);

            changed = true;
        }
        else if (accessError)
        {
            SetStatus(channel, OctorateInventoryImportStatus.AwaitingChannelAccess, null);
            changed = true;
        }

        if (changed)
            channel.UpdatedAt = Now();

        return changed;
    }

    private void SetStatus(OctorateInventoryImportChannel channel, OctorateInventoryImportStatus status, string? errorCode)
    {
        channel.Status = status;
        channel.ErrorCode = errorCode;
        channel.UpdatedAt = Now();
    }

    private async Task StopChannelAsync(OctorateInventoryImportChannel channel, Failure failure, CancellationToken ct)
    {
        SetStatus(channel, failure.Status, failure.Code);
        await db.SaveChangesAsync(ct);
        logger.LogWarning(
            "Existing inventory of org {OrgId}, channel {ChannelCode} stopped: {Status} ({Error})",
            channel.OrgId, channel.ChannelCode, failure.Status, failure.Code);
    }

    private static Failure WorstOf(IReadOnlyList<Failure> failures) =>
        failures.FirstOrDefault(f => f.Status == OctorateInventoryImportStatus.NeedsAttention)
        ?? failures.FirstOrDefault()
        ?? new Failure(OctorateInventoryErrorCodes.D6ResultUnknown, OctorateInventoryImportStatus.NeedsAttention, false);

    private static Failure Classify(OctorateException exception) => exception switch
    {
        OctorateRateLimitException => new Failure(exception.Code, OctorateInventoryImportStatus.NeedsAttention, true),
        OctorateAuthException => new Failure(exception.Code, OctorateInventoryImportStatus.NeedsAttention, true),
        OctorateWrongEnvironmentException => new Failure(exception.Code, OctorateInventoryImportStatus.NeedsAttention, true),
        OctorateServerException { OctorateStatusCode: 550 } => new Failure(OctorateInventoryErrorCodes.D6ChannelFailed, OctorateInventoryImportStatus.Failed, false),
        OctorateServerException => new Failure(OctorateInventoryErrorCodes.D6ResultUnknown, OctorateInventoryImportStatus.NeedsAttention, false),
        OctorateNotFoundException => new Failure(exception.Code, OctorateInventoryImportStatus.Failed, false),
        OctorateConflictException => new Failure(exception.Code, OctorateInventoryImportStatus.Failed, false),
        OctorateRequestRejectedException => new Failure(exception.Code, OctorateInventoryImportStatus.Failed, false),
        _ => new Failure(exception.Code, OctorateInventoryImportStatus.NeedsAttention, false),
    };

    /// <summary>The summary of the channels: done when all are, a person is needed before a failure, otherwise the earliest step still to do.</summary>
    internal static OctorateInventoryImportStatus Aggregate(IReadOnlyCollection<OctorateInventoryImportChannel> channels)
    {
        if (channels.Count == 0)
            return OctorateInventoryImportStatus.Draft;

        if (channels.All(c => c.Status == OctorateInventoryImportStatus.Completed))
            return OctorateInventoryImportStatus.Completed;

        if (channels.Any(c => c.Status == OctorateInventoryImportStatus.NeedsAttention))
            return OctorateInventoryImportStatus.NeedsAttention;

        if (channels.Any(c => c.Status == OctorateInventoryImportStatus.Failed))
            return OctorateInventoryImportStatus.Failed;

        return channels.Where(c => c.Status != OctorateInventoryImportStatus.Completed).Min(c => c.Status);
    }

    private void ApplyBatchStatus(OctorateInventoryImportBatch batch)
    {
        var status = Aggregate(batch.Channels);
        var now = Now();
        batch.Status = status;
        batch.ErrorCode = status switch
        {
            OctorateInventoryImportStatus.NeedsAttention => batch.Channels.FirstOrDefault(c => c.Status == status)?.ErrorCode,
            OctorateInventoryImportStatus.Failed => batch.Channels.FirstOrDefault(c => c.Status == status)?.ErrorCode,
            _ => null,
        };
        batch.CompletedAt = status == OctorateInventoryImportStatus.Completed ? batch.CompletedAt ?? now : null;
        batch.UpdatedAt = now;
    }

    private async Task RefreshBatchStatusAsync(Guid orgId, Guid batchId, CancellationToken ct)
    {
        var batch = await db.OctorateInventoryImportBatches
            .Include(b => b.Channels)
            .FirstOrDefaultAsync(b => b.OrgId == orgId && b.Id == batchId, ct);
        if (batch is null)
            return;

        ApplyBatchStatus(batch);
        await db.SaveChangesAsync(ct);
    }

    private Task<IAsyncDisposable?> TryLockAsync(Guid orgId, string channelCode, CancellationToken ct) =>
        PostgresAdvisoryLocks.TryAcquireSessionLockAsync(db, PostgresAdvisoryLocks.Scope.OctorateInventoryImport, $"{orgId:N}:{channelCode}", ct);

    private static List<OctorateInventoryImportChannel> Ordered(OctorateInventoryImportBatch batch) =>
        [.. batch.Channels.OrderBy(c => c.ChannelCode, StringComparer.Ordinal)];

    private static OctorateInventoryImportChannel ChannelOf(OctorateInventoryImportBatch batch, string channelCode)
    {
        var code = channelCode?.Trim();
        return batch.Channels.FirstOrDefault(c => string.Equals(c.ChannelCode, code, StringComparison.Ordinal))
               ?? throw new NotFoundException("Channel not in the import.")
               {
                   Code = "existing_inventory_channel_not_found",
                   MessageKey = "ExistingInventoryChannelNotFound",
               };
    }

    private static List<Guid> PropertyIdsOf(OctorateInventoryImportBatch batch) => ParseIds(batch.ScopePropertyIdsJson);

    internal static HashSet<Guid> ScopeIds(OctorateInventoryImportBatch batch) => [.. PropertyIdsOf(batch)];

    internal static List<Guid> ParseIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<Guid>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static List<string> ParseAccommodationIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            var ids = JsonSerializer.Deserialize<List<string?>>(json, Json) ?? [];
            return
            [
                .. ids
                    .Where(id => !string.IsNullOrEmpty(id))
                    .Select(id => id!)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal),
            ];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlySet<string> NormalizeIds(IReadOnlyCollection<string>? ids)
    {
        if (ids is null || ids.Count == 0)
            return NoIds;

        if (ids.Count > MaxAssignmentsPerRequest)
            throw new DomainRuleException("existing_inventory_scope_invalid", "ExistingInventoryScopeInvalid");

        return ids
            .Select(id => id?.Trim())
            .Where(id => !string.IsNullOrEmpty(id) && id.Length <= OctorateInventoryImportItem.IdMaxLength)
            .Select(id => id!)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string? Cut(string? value, int maxLength)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private DateTime Now() => timeProvider.GetUtcNow().UtcDateTime;

    private void Audit(string action, Guid orgId, Guid batchId, string? channelCode, int count, string? userId) =>
        logger.LogInformation(
            AuditEvent,
            "Octorate existing inventory {Action}: batch {BatchId} of org {OrgId}, channel {ChannelCode}, count {Count}, by user {UserId}",
            action, batchId, orgId, channelCode, count, userId);

    private static NotFoundException BatchNotFound() =>
        new("Existing inventory import not found.")
        {
            Code = "existing_inventory_batch_not_found",
            MessageKey = "ExistingInventoryBatchNotFound",
        };

    private static NotFoundException PropertyNotFound() =>
        new("Property not found for the Octorate import.")
        {
            Code = "octorate_property_not_found",
            MessageKey = "OctoratePropertyNotFound",
        };

    private static DomainConflictException IntentConflict() => new("inventory_intent_conflict", "InventoryIntentConflict");

    private enum ItemDecision
    {
        Eligible,

        Rejected,

        OutOfScope,

        LeftForLater,

        Pending,

        NotImported,
    }

    private sealed record ItemPlan(ItemDecision Decision, Guid? PropertyId);

    private sealed record ConnectTarget(string AccommodationId, string HotelId);

    private sealed record Failure(string Code, OctorateInventoryImportStatus Status, bool StopsChannel);

    private sealed record BookingOutcome(Failure? Failure);

    private sealed record BatchScope(IReadOnlyDictionary<Guid, OctorateInventoryScenario> Intents, IReadOnlySet<Guid> PropertyIds);

    /// <summary>
    /// The listings a caller sees, as the mapping list shows them (<c>OctorateMappingController</c>): all of them to a caller who reaches the whole
    /// org, otherwise those proposed or confirmed to a property it reaches, or ambiguous between properties of which it reaches one.
    /// </summary>
    private sealed class Audience(bool everything, IReadOnlySet<Guid> reachable)
    {
        public static Audience Everyone { get; } = new(true, new HashSet<Guid>());

        public bool Sees(ChannelMappingRow? row)
        {
            if (everything)
                return true;

            if (row is null)
                return false;

            return row.Property is { } property ? reachable.Contains(property.Id) : row.Candidates.Any(c => reachable.Contains(c.Id));
        }
    }
}
