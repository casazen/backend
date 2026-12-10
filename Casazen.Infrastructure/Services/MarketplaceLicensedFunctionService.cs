using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Octorate;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// <see cref="IMarketplaceLicensedFunctionService"/> (E09/F02/US02/T01, NF-56, MKT-03, PO-12, D21): the functions of the channel manager's license for a
/// property, read from the property's <see cref="MarketplaceActivation"/> rows of kind <c>LicensedFunction</c> and from one live read of the license
/// (<see cref="IOctorateApiClient.GetAccommodationLicenseAsync"/>). CasaZen never writes the license: a request is a row that says the host asked.
/// </summary>
/// <remarks>
/// <para><b>One row for each property and module.</b> The license is the accommodation's, so the row has the property (<c>PropertyId</c>), and the
/// unique index on org, property, kind and target keeps it single: two requests that race get one row, the loser is answered with the winner's.</para>
/// <para><b>Only the license decides.</b> A module the license shows on is Active, verified and no longer declared; a verified Active module the license
/// shows off is To fix (<see cref="MarketplaceFunctionErrorCodes.LicenseModuleOff"/>); a module the license does not state changes nothing, because an
/// absent flag is not an off flag; a Requested row waits. The reads and the writes happen only with the connector on and the org connected
/// (<see cref="MarketplaceReads.ConnectedAccountAsync"/>), and an Octorate failure is raised as it is: nothing is recorded on a read that failed. The one exception is
/// asking again for a request under way while the channel manager cannot be read (no answer, a 5xx, the quota used): that request is returned as it is,
/// so that asking again always gives the same one.</para>
/// <para><b>Last read.</b> The plan and the room limit of the last live read are kept in memory for a week, by org, property and accommodation (a
/// property linked to another accommodation starts again), not in a table: after a restart they are absent until the next read, and
/// <see cref="MarketplaceFunctionList.LicenseReadAt"/> says so. Only the plan and the number are kept, never the answer of Octorate.</para>
/// <para><b>Logs.</b> Ids, the module code and counts: never a name of a property, a body of Octorate or a token.</para>
/// </remarks>
public sealed class MarketplaceLicensedFunctionService(
    AppDbContext db,
    IOctorateApiClient client,
    IOctorateOrgScope orgScope,
    IFeatureFlags featureFlags,
    IHostEnvironment hostEnvironment,
    IMarketplaceTexts texts,
    IMemoryCache cache,
    TimeProvider timeProvider,
    ILogger<MarketplaceLicensedFunctionService> logger) : IMarketplaceLicensedFunctionService
{
    internal const string RequestGuidanceKey = "Marketplace.Function.RequestGuidance";

    private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromDays(7);

    public async Task<MarketplaceFunctionList> ListAsync(
        Guid orgId,
        HostScope scope,
        Guid propertyId,
        string language = MarketplaceLanguages.Italian,
        CancellationToken ct = default)
    {
        MarketplaceReads.EnsureSameOrg(orgId, scope);
        var lang = MarketplaceLanguages.Normalize(language);
        var propertyName = await PropertyNameAsync(orgId, scope, propertyId, ct);
        var link = await RequireLinkAsync(orgId, propertyId, ct);

        var rows = await RowsAsync(orgId, propertyId, ct);
        return BuildList(propertyId, propertyName, rows, SnapshotOf(orgId, propertyId, link), lang);
    }

    public async Task<MarketplaceFunctionList> RefreshAsync(
        Guid orgId,
        HostScope scope,
        Guid propertyId,
        string language = MarketplaceLanguages.Italian,
        CancellationToken ct = default)
    {
        MarketplaceReads.EnsureSameOrg(orgId, scope);
        var lang = MarketplaceLanguages.Normalize(language);
        var propertyName = await PropertyNameAsync(orgId, scope, propertyId, ct);
        var link = await RequireLinkAsync(orgId, propertyId, ct);

        await ReadAndApplyAsync(orgId, propertyId, link, ct);

        var rows = await RowsAsync(orgId, propertyId, ct);
        return BuildList(propertyId, propertyName, rows, SnapshotOf(orgId, propertyId, link), lang);
    }

    public async Task<MarketplaceFunctionEntry> RequestAsync(
        Guid orgId,
        HostScope scope,
        Guid propertyId,
        string moduleCode,
        string userId,
        string language = MarketplaceLanguages.Italian,
        CancellationToken ct = default)
    {
        MarketplaceReads.EnsureSameOrg(orgId, scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var code = moduleCode?.Trim();
        if (code is null || !MarketplaceLicensedFunctions.IsKnown(code))
            throw FunctionUnknown();

        var lang = MarketplaceLanguages.Normalize(language);
        var propertyName = await PropertyNameAsync(orgId, scope, propertyId, ct);
        var link = await RequireLinkAsync(orgId, propertyId, ct);

        // The license is read first and applied: what it shows is recorded even when it is the reason of the refusal, so that the card of a module that
        // is already on says Active at once instead of waiting for the daily check.
        OctorateLicense license;
        try
        {
            license = await ReadAndApplyAsync(orgId, propertyId, link, ct);
        }
        catch (OctorateException ex) when (ex is OctorateRateLimitException or OctorateServerException)
        {
            var waiting = await RequestUnderWayAsync(orgId, propertyId, code, ct);
            if (waiting is null)
                throw;

            logger.LogWarning(
                "Licensed function {Code} asked again for property {PropertyId} of org {OrgId} by {UserId}: the license could not be read ({Error}), activation {ActivationId} is returned as it is",
                code, propertyId, orgId, userId, ex.Code, waiting.Id);
            return EntryOf(code, waiting, propertyName, lang);
        }

        if (license.Modules.TryGetValue(code, out var isOn) && isOn)
            throw new DomainConflictException(MarketplaceFunctionErrorCodes.AlreadyActive, "MarketplaceFunctionAlreadyActive");

        var row = await RecordRequestAsync(orgId, propertyId, code, ct);
        logger.LogInformation(
            "Licensed function {Code} asked for property {PropertyId} of org {OrgId} by {UserId}: activation {ActivationId} is {Status}",
            code, propertyId, orgId, userId, row.Id, row.Status);
        return EntryOf(code, row, propertyName, lang);
    }

    public async Task<MarketplaceFunctionBulkRequest> RequestForAllAsync(
        Guid orgId,
        HostScope scope,
        string moduleCode,
        string userId,
        string language = MarketplaceLanguages.Italian,
        CancellationToken ct = default)
    {
        MarketplaceReads.EnsureSameOrg(orgId, scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var code = moduleCode?.Trim();
        if (code is null || !MarketplaceLicensedFunctions.IsKnown(code))
            throw FunctionUnknown();

        var lang = MarketplaceLanguages.Normalize(language);
        var connectionKey = await MarketplaceReads.ConnectedAccountAsync(db, featureFlags, hostEnvironment, orgId, ct)
            ?? throw new DomainConflictException(MarketplaceActivationErrorCodes.OctorateNotConnected, "MarketplaceOctorateNotConnected");

        var properties = await db.Properties.AsNoTracking()
            .Where(p => p.OrgId == orgId)
            .InScope(scope)
            .OrderBy(p => p.Name)
            .ThenBy(p => p.Id)
            .Select(p => new MarketplacePropertyRef(p.Id, p.Name))
            .ToListAsync(ct);
        var propertyIds = properties.Select(p => p.Id).ToList();
        var linked = (await db.OctorateListingMappings.AsNoTracking()
                .Where(m => m.OrgId == orgId
                            && m.ConnectionId == connectionKey
                            && m.Status == OctorateMappingStatus.Confirmed
                            && m.PropertyId != null
                            && propertyIds.Contains(m.PropertyId.Value))
                .Select(m => m.PropertyId!.Value)
                .ToListAsync(ct))
            .ToHashSet();

        var requested = new List<MarketplacePropertyRef>();
        var alreadyActive = new List<MarketplacePropertyRef>();
        var notLinked = properties.Where(p => !linked.Contains(p.Id)).ToList();
        var notDone = new List<MarketplacePropertyRef>();
        var stopped = false;

        foreach (var property in properties.Where(p => linked.Contains(p.Id)))
        {
            if (stopped)
            {
                notDone.Add(property);
                continue;
            }

            ct.ThrowIfCancellationRequested();
            try
            {
                var entry = await RequestAsync(orgId, scope, property.Id, code, userId, lang, ct);
                (entry.Status == MarketplaceFunctionStatus.Active ? alreadyActive : requested).Add(property);
            }
            catch (DomainConflictException ex) when (ex.Code == MarketplaceFunctionErrorCodes.AlreadyActive)
            {
                alreadyActive.Add(property);
            }
            catch (OctorateException ex) when (ex is OctorateRateLimitException or OctorateServerException && requested.Count + alreadyActive.Count > 0)
            {
                logger.LogWarning(
                    "Licensed function {Code} asked for org {OrgId} by {UserId}: the channel manager stopped answering ({Error}), the remaining properties are left to ask again",
                    code, orgId, userId, ex.Code);
                stopped = true;
                notDone.Add(property);
            }
        }

        logger.LogInformation(
            "Licensed function {Code} asked for org {OrgId} by {UserId}: {Requested} requested, {AlreadyActive} already active, {NotLinked} not linked, {NotDone} not done",
            code, orgId, userId, requested.Count, alreadyActive.Count, notLinked.Count, notDone.Count);
        return new MarketplaceFunctionBulkRequest(code, texts.Get($"Marketplace.Licensed.{code}.Name", lang), requested, alreadyActive, notLinked, notDone);
    }

    public async Task ReconcileAsync(Guid orgId, Guid propertyId, CancellationToken ct = default)
    {
        if (orgId == Guid.Empty)
            throw new ArgumentException("A reconciliation is for an organization.", nameof(orgId));

        var belongs = await db.Properties.AsNoTracking().AnyAsync(p => p.OrgId == orgId && p.Id == propertyId, ct);
        if (!belongs)
            throw MarketplaceReads.PropertyNotFound();

        var link = await RequireLinkAsync(orgId, propertyId, ct);
        await ReadAndApplyAsync(orgId, propertyId, link, ct);
    }

    public async Task<bool> ReconcileIfStaleAsync(Guid orgId, Guid propertyId, TimeSpan maxAge, CancellationToken ct = default)
    {
        if (orgId == Guid.Empty)
            throw new ArgumentException("A reconciliation is for an organization.", nameof(orgId));

        var belongs = await db.Properties.AsNoTracking().AnyAsync(p => p.OrgId == orgId && p.Id == propertyId, ct);
        if (!belongs)
            throw MarketplaceReads.PropertyNotFound();

        var link = await RequireLinkAsync(orgId, propertyId, ct);
        if (SnapshotOf(orgId, propertyId, link) is { } last && Now() - last.ReadAt < maxAge)
            return false;

        await ReadAndApplyAsync(orgId, propertyId, link, ct);
        return true;
    }

    private sealed record Link(string AccommodationId);

    private async Task<string> PropertyNameAsync(Guid orgId, HostScope scope, Guid propertyId, CancellationToken ct)
    {
        var found = await db.Properties.AsNoTracking()
            .Where(p => p.OrgId == orgId && p.Id == propertyId)
            .InScope(scope)
            .Select(p => new { p.Name })
            .FirstOrDefaultAsync(ct);
        return found?.Name ?? throw MarketplaceReads.PropertyNotFound();
    }

    private async Task<Link> RequireLinkAsync(Guid orgId, Guid propertyId, CancellationToken ct) =>
        new Link(await MarketplaceReads.RequireLinkedAccommodationAsync(db, featureFlags, hostEnvironment, orgId, propertyId, ct));

    private async Task<List<MarketplaceActivation>> RowsAsync(Guid orgId, Guid propertyId, CancellationToken ct) =>
        await db.MarketplaceActivations.AsNoTracking()
            .Where(a => a.OrgId == orgId && a.PropertyId == propertyId && a.Kind == MarketplaceActivationKind.LicensedFunction)
            .ToListAsync(ct);

    private async Task<OctorateLicense> ReadAndApplyAsync(Guid orgId, Guid propertyId, Link link, CancellationToken ct)
    {
        OctorateLicense license;
        using (orgScope.Use(orgId))
            license = await client.GetAccommodationLicenseAsync(link.AccommodationId, ct);

        await ApplyAsync(orgId, propertyId, license, ct);
        cache.Set(
            SnapshotKey(orgId, propertyId, link),
            new LicenseSnapshot(license.Tier, license.RoomsLimit, Now()),
            new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = SnapshotLifetime });
        return license;
    }

    private async Task ApplyAsync(Guid orgId, Guid propertyId, OctorateLicense license, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var outcome = await ReconcileRowsAsync(orgId, propertyId, license, ct);
            try
            {
                await db.SaveChangesAsync(ct);
                if (outcome.Activated + outcome.Flagged > 0)
                {
                    logger.LogInformation(
                        "License of property {PropertyId} of org {OrgId} reconciled: {Activated} functions Active, {Flagged} to fix",
                        propertyId, orgId, outcome.Activated, outcome.Flagged);
                }

                return;
            }
            catch (DbUpdateException ex) when (attempt < 2)
            {
                logger.LogInformation(
                    "License of property {PropertyId} of org {OrgId}: the rows were written meanwhile ({Error}), applying it again",
                    propertyId, orgId, ex.GetType().Name);
                ForgetTrackedRows();
            }
        }
    }

    private async Task<Reconciled> ReconcileRowsAsync(Guid orgId, Guid propertyId, OctorateLicense license, CancellationToken ct)
    {
        var now = Now();
        var rows = await db.MarketplaceActivations
            .Where(a => a.OrgId == orgId && a.PropertyId == propertyId && a.Kind == MarketplaceActivationKind.LicensedFunction)
            .ToListAsync(ct);

        var activated = 0;
        var flagged = 0;
        foreach (var code in MarketplaceLicensedFunctions.Codes)
        {
            if (!license.Modules.TryGetValue(code, out var isOn))
                continue;

            var row = rows.FirstOrDefault(r => string.Equals(r.TargetCode, code, StringComparison.Ordinal));
            if (isOn)
            {
                if (row is null)
                {
                    db.MarketplaceActivations.Add(new MarketplaceActivation
                    {
                        OrgId = orgId,
                        PropertyId = propertyId,
                        Kind = MarketplaceActivationKind.LicensedFunction,
                        TargetCode = code,
                        Status = MarketplaceActivationStatus.Active,
                        IsDeclared = false,
                        VerifiedAt = now,
                        LastSyncedAt = now,
                        CreatedAt = now,
                        UpdatedAt = now,
                    });
                    activated++;
                }
                else if (row.Status != MarketplaceActivationStatus.Active)
                {
                    row.Status = MarketplaceActivationStatus.Active;
                    row.IsDeclared = false;
                    row.DeclaredAt = null;
                    row.VerifiedAt = now;
                    row.LastErrorCode = null;
                    row.LastErrorAt = null;
                    row.ChangeRequestedAt = null;
                    row.LastSyncedAt = now;
                    row.UpdatedAt = now;
                    activated++;
                }
                else
                {
                    row.IsDeclared = false;
                    row.VerifiedAt ??= now;
                    row.LastSyncedAt = now;
                    row.UpdatedAt = now;
                }
            }
            else if (row is not null)
            {
                if (row is { Status: MarketplaceActivationStatus.Active, VerifiedAt: not null })
                {
                    row.Status = MarketplaceActivationStatus.ToFix;
                    row.LastErrorCode = MarketplaceFunctionErrorCodes.LicenseModuleOff;
                    row.LastErrorAt = now;
                    row.ChangeRequestedAt = null;
                    row.LastSyncedAt = now;
                    row.UpdatedAt = now;
                    flagged++;
                }
                else
                {
                    row.LastSyncedAt = now;
                    row.UpdatedAt = now;
                }
            }
        }

        return new Reconciled(activated, flagged);
    }

    /// <summary>
    /// Creates the request of the module for the property, or returns the one that exists. A request under way (and a module that is Active) is
    /// returned as it is; a module to fix, or turned off, is asked for again. A request that lost a race on the unique index returns the winner's row.
    /// </summary>
    private async Task<MarketplaceActivation> RecordRequestAsync(Guid orgId, Guid propertyId, string code, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var now = Now();
            var row = await db.MarketplaceActivations.FirstOrDefaultAsync(
                a => a.OrgId == orgId
                     && a.PropertyId == propertyId
                     && a.Kind == MarketplaceActivationKind.LicensedFunction
                     && a.TargetCode == code,
                ct);

            if (row is { Status: MarketplaceActivationStatus.Requested or MarketplaceActivationStatus.Pending or MarketplaceActivationStatus.Active })
                return row;

            if (row is null)
            {
                row = new MarketplaceActivation
                {
                    OrgId = orgId,
                    PropertyId = propertyId,
                    Kind = MarketplaceActivationKind.LicensedFunction,
                    TargetCode = code,
                    Status = MarketplaceActivationStatus.Requested,
                    IsDeclared = true,
                    DeclaredAt = now,
                    RequestedAt = now,
                    LastSyncedAt = now,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                db.MarketplaceActivations.Add(row);
            }
            else
            {
                row.Status = MarketplaceActivationStatus.Requested;
                row.IsDeclared = true;
                row.DeclaredAt = now;
                row.RequestedAt = now;
                row.VerifiedAt = null;
                row.LastErrorCode = null;
                row.LastErrorAt = null;
                row.ChangeRequestedAt = null;
                row.LastSyncedAt = now;
                row.UpdatedAt = now;
            }

            try
            {
                await db.SaveChangesAsync(ct);
                return row;
            }
            catch (DbUpdateException) when (attempt < 2)
            {
                ForgetTrackedRows();
            }
        }
    }

    private async Task<MarketplaceActivation?> RequestUnderWayAsync(Guid orgId, Guid propertyId, string code, CancellationToken ct)
    {
        return await db.MarketplaceActivations.AsNoTracking().FirstOrDefaultAsync(
            a => a.OrgId == orgId
                 && a.PropertyId == propertyId
                 && a.Kind == MarketplaceActivationKind.LicensedFunction
                 && a.TargetCode == code
                 && (a.Status == MarketplaceActivationStatus.Requested || a.Status == MarketplaceActivationStatus.Pending),
            ct);
    }

    private void ForgetTrackedRows()
    {
        foreach (var entry in db.ChangeTracker.Entries<MarketplaceActivation>().ToList())
            entry.State = EntityState.Detached;
    }

    private sealed record Reconciled(int Activated, int Flagged);

    private sealed record LicenseSnapshot(string? Tier, int? RoomsLimit, DateTime ReadAt);

    private LicenseSnapshot? SnapshotOf(Guid orgId, Guid propertyId, Link link) =>
        cache.TryGetValue(SnapshotKey(orgId, propertyId, link), out LicenseSnapshot? snapshot) ? snapshot : null;

    private static string SnapshotKey(Guid orgId, Guid propertyId, Link link) =>
        $"marketplace-license:{orgId:N}:{propertyId:N}:{link.AccommodationId}";

    private MarketplaceFunctionList BuildList(
        Guid propertyId,
        string propertyName,
        IReadOnlyCollection<MarketplaceActivation> rows,
        LicenseSnapshot? snapshot,
        string language)
    {
        var entries = MarketplaceLicensedFunctions.Codes
            .Select(code => EntryOf(code, rows.FirstOrDefault(r => string.Equals(r.TargetCode, code, StringComparison.Ordinal)), propertyName, language))
            .ToList();
        return new MarketplaceFunctionList(
            propertyId,
            snapshot?.Tier,
            snapshot?.RoomsLimit,
            snapshot?.RoomsLimit == 0,
            snapshot?.ReadAt,
            entries);
    }

    private MarketplaceFunctionEntry EntryOf(string code, MarketplaceActivation? row, string propertyName, string language)
    {
        var status = StatusOf(row);
        var name = texts.Get($"Marketplace.Licensed.{code}.Name", language);
        return new MarketplaceFunctionEntry(
            code,
            name,
            status,
            row?.Id,
            row?.IsDeclared ?? false,
            row?.RequestedAt,
            row?.VerifiedAt,
            row?.LastSyncedAt,
            row?.LastErrorCode,
            row?.ChangeRequestedAt,
            status == MarketplaceFunctionStatus.Active ? null : texts.Get(RequestGuidanceKey, language, name, propertyName));
    }

    private static MarketplaceFunctionStatus StatusOf(MarketplaceActivation? row) => row?.Status switch
    {
        MarketplaceActivationStatus.Active => MarketplaceFunctionStatus.Active,
        MarketplaceActivationStatus.ToFix => MarketplaceFunctionStatus.ToFix,
        MarketplaceActivationStatus.Requested or MarketplaceActivationStatus.Pending => MarketplaceFunctionStatus.Requested,
        _ => MarketplaceFunctionStatus.NotActive,
    };

    private DateTime Now() => timeProvider.GetUtcNow().UtcDateTime;

    private static NotFoundException FunctionUnknown() =>
        new("The function is not one of the modules of the license.")
        {
            Code = MarketplaceFunctionErrorCodes.Unknown,
            MessageKey = "MarketplaceFunctionUnknown",
        };
}
