using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Octorate;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed record PropertyActivationServicesView(
    string[]? RequiredPortals, string[] PendingPortals, bool ComplianceAvailable, bool ComplianceApplies, string? PreparationStatus,
    string? PreparationReason, DateTime? LastCheckedAt, string AssociationStatus, bool ManagedByStaff, DateTime? AccommodationVerifiedAt,
    string? VerifiedLicenseTier, int? VerifiedRoomsLimit, DateOnly? VerifiedLicenseExpiry, int? InventoryRoomCount, string? LicenseBlockReason,
    OctorateSyncView? Sync = null);

public sealed record PropertyConnectionState(
    Guid PropertyId, string AssociationStatus, string? PreparationStatus, string? PreparationReason, DateTime? LastCheckedAt,
    DateTime? AccommodationVerifiedAt, string? VerifiedLicenseTier, int? VerifiedRoomsLimit, DateOnly? VerifiedLicenseExpiry,
    int? InventoryRoomCount, string? LicenseBlockReason, bool Synced = false);

public sealed record OctorateSyncStep(string Key, string State);

// Ready means CasaZen and Octorate are in sync. Portals, messages and police and ISTAT sending stay the host's choice and never hold it back.
public sealed record OctorateSyncView(bool Ready, IReadOnlyList<OctorateSyncStep> Steps, string? Messages);

public static class OctorateSyncStates
{
    public const string Done = "done";
    public const string Pending = "pending";
    public const string Failed = "failed";
}

public sealed class PropertyActivationServices(AppDbContext db, IOnboardingAssistService assist, IHostEnvironment host, OctorateMasterBoundary masterBoundary)
{
    public async Task<PropertyActivationServicesView> GetAsync(HostScope scope, Guid propertyId, CancellationToken ct) =>
        await ViewAsync(await PropertyAsync(scope, propertyId, false, ct), ct);

    public Task<List<PropertyConnectionState>> ConnectionsAsync(HostScope scope, CancellationToken ct) =>
        ConnectionStatesAsync(scope.OrgId,
            db.Properties.AsNoTracking().Where(p => p.OrgId == scope.OrgId && p.RentalMode == RentalMode.Short).InScope(scope), ct);

    public async Task<PropertyActivationServicesView> SetPortalsAsync(HostScope scope, Guid propertyId, string[] portals, CancellationToken ct)
    {
        var property = await PropertyAsync(scope, propertyId, true, ct);
        if (portals.Length > 40 || portals.Any(c => c is null || c.Length is < 1 or > 18 || !c.All(char.IsAsciiDigit))
            || portals.Distinct(StringComparer.Ordinal).Count() != portals.Length)
            throw Invalid("activation_portals_invalid");
        if (portals.Length > 0)
            await RequireLinkedAsync(scope.OrgId, [propertyId], ct);
        var known = await db.MarketplacePortals.Where(p => p.Category == MarketplacePortalCategory.Ota && portals.Contains(p.PortalCode))
            .Select(p => p.PortalCode).CountAsync(ct);
        if (known != portals.Length)
            throw Invalid("activation_portals_invalid");
        property.RequiredActivationPortalsJson = JsonSerializer.Serialize(portals);
        await db.SaveChangesAsync(ct);
        return await ViewAsync(property, ct);
    }

    public async Task<AssistRequestView> RequestAsync(
        HostScope scope, string userId, Guid propertyId, string service, CancellationToken ct)
    {
        var property = await PropertyAsync(scope, propertyId, false, ct);
        var state = await ViewAsync(property, ct);
        if (!state.ComplianceAvailable || !state.ComplianceApplies)
            throw Invalid("activation_compliance_not_available");
        var context = service switch
        {
            "alloggiati" => OnboardingAssistContexts.PanelPolice,
            "istat" => OnboardingAssistContexts.PanelIstat,
            _ => throw Invalid("activation_compliance_not_available"),
        };
        return await assist.RequestAsync(scope, userId, new AssistRequestInput(OnboardingPartKey.Compliance, context, propertyId), ct);
    }

    private async Task<PropertyActivationServicesView> ViewAsync(Property property, CancellationToken ct)
    {
        var required = property.RequiredActivationPortalsJson is { } json ? JsonSerializer.Deserialize<string[]>(json) : null;
        var pending = Array.Empty<string>();
        if (required is { Length: > 0 })
        {
            var active = await db.MarketplaceActivations.AsNoTracking()
                .Where(a => a.OrgId == property.OrgId && a.PropertyId == property.Id && a.Kind == MarketplaceActivationKind.Channel
                    && a.Status == MarketplaceActivationStatus.Active && a.VerifiedAt != null)
                .Select(a => a.TargetCode).ToArrayAsync(ct);
            pending = required.Except(active, StringComparer.Ordinal).ToArray();
        }
        var connection = (await ConnectionStatesAsync(property.OrgId,
            db.Properties.AsNoTracking().Where(p => p.OrgId == property.OrgId && p.Id == property.Id), ct)).Single();
        var sync = (await SyncAsync(property.OrgId, [property.Id], ct)).GetValueOrDefault(property.Id);
        var managedByStaff = await masterBoundary.IsManagedAsync(property.OrgId, ct)
            || await masterBoundary.IsAwaitingAssignmentAsync(property.OrgId, ct);
        return new PropertyActivationServicesView(required, pending, property.IsActive && property.PublishedOnSite && required is not null && pending.Length == 0,
            property.Country == "IT", connection.PreparationStatus, connection.PreparationReason,
            connection.LastCheckedAt, connection.AssociationStatus, managedByStaff, connection.AccommodationVerifiedAt, connection.VerifiedLicenseTier,
            connection.VerifiedRoomsLimit, connection.VerifiedLicenseExpiry, connection.InventoryRoomCount, connection.LicenseBlockReason, sync);
    }

    private async Task<List<PropertyConnectionState>> ConnectionStatesAsync(Guid orgId, IQueryable<Property> visible, CancellationToken ct)
    {
        var environment = OctorateEnvironments.Of(host);
        var preparations = db.OctoratePreparations.AsNoTracking().Where(row => row.OrgId == orgId && row.Environment == environment);
        var rows = await (
            from property in visible
            join mapping in ConfirmedListings(orgId) on (Guid?)property.Id equals mapping.PropertyId into mappings
            from mapping in mappings.DefaultIfEmpty()
            join preparation in preparations on property.Id equals preparation.PropertyId into matchingPreparations
            from preparation in matchingPreparations.DefaultIfEmpty()
            select new
            {
                property.Id,
                Association = mapping == null ? "Unlinked" : mapping.OctorateProductId == null || mapping.OctorateProductId == "" ? "NeedsRoom" : "Linked",
                Status = (OctoratePreparationStatus?)preparation.Status,
                preparation.ErrorCode,
                preparation.LastFailedOperation,
                preparation.LastCheckedAt,
                preparation.AccommodationVerifiedAt,
                preparation.VerifiedLicenseTier,
                preparation.VerifiedRoomsLimit,
                preparation.VerifiedLicenseExpiry,
                preparation.InventoryRoomCount,
            }).ToListAsync(ct);
        var sync = await SyncAsync(orgId, rows.Select(row => row.Id).ToArray(), ct);
        return rows.Select(row => new PropertyConnectionState(row.Id, row.Association, row.Status?.ToString(),
            row.Status is { } status ? OctoratePreparationService.HostReason(status, row.ErrorCode, row.LastFailedOperation) : null, row.LastCheckedAt,
            row.AccommodationVerifiedAt, row.VerifiedLicenseTier, row.VerifiedRoomsLimit, row.VerifiedLicenseExpiry, row.InventoryRoomCount,
            OctoratePreparationService.ObservedLicenseBlock(row.ErrorCode, row.AccommodationVerifiedAt, row.VerifiedLicenseTier,
                row.VerifiedLicenseExpiry), sync.GetValueOrDefault(row.Id)?.Ready == true)).ToList();
    }

    private async Task<Dictionary<Guid, OctorateSyncView>> SyncAsync(Guid orgId, Guid[] propertyIds, CancellationToken ct)
    {
        var environment = OctorateEnvironments.Of(host);
        var links = (await ConfirmedListings(orgId)
                .Where(m => m.PropertyId != null && propertyIds.Contains(m.PropertyId.Value))
                .Select(m => new { PropertyId = m.PropertyId!.Value, m.OctorateProductId, m.BookingsImportedThrough })
                .ToListAsync(ct))
            .GroupBy(m => m.PropertyId).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
        var preparations = (await db.OctoratePreparations.AsNoTracking()
                .Where(row => row.OrgId == orgId && row.Environment == environment && propertyIds.Contains(row.PropertyId))
                .Select(row => new { row.Id, row.PropertyId, row.Status })
                .ToListAsync(ct))
            .GroupBy(row => row.PropertyId).ToDictionary(g => g.Key, g => g.First());
        var publicationIds = preparations.Values.Select(row => OctorateLinkActivation.PublicationIdOf(row.Id)).ToArray();
        var publications = await db.CalendarChangeProcesses.AsNoTracking()
            .Where(process => process.OrgId == orgId && publicationIds.Contains(process.Id))
            .ToDictionaryAsync(process => process.Id, process => process.State, ct);
        var messages = (await db.OtaMessageSyncStates.AsNoTracking()
                .Where(s => s.OrgId == orgId && s.PropertyId != null && propertyIds.Contains(s.PropertyId.Value))
                .Select(s => new { PropertyId = s.PropertyId!.Value, s.LastError, s.InitialImportCompletedAt, s.LastRecentPassAt, s.UpdatedAt })
                .ToListAsync(ct))
            .GroupBy(s => s.PropertyId).ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.UpdatedAt).First());

        var views = new Dictionary<Guid, OctorateSyncView>();
        foreach (var propertyId in propertyIds)
        {
            var link = links.GetValueOrDefault(propertyId);
            var preparation = preparations.GetValueOrDefault(propertyId);
            if (link is null && preparation is null)
                continue;

            var steps = new List<OctorateSyncStep>
            {
                new("structure", link is not null ? OctorateSyncStates.Done : OctorateSyncStates.Pending),
                new("room", string.IsNullOrEmpty(link?.OctorateProductId) ? OctorateSyncStates.Pending : OctorateSyncStates.Done),
            };
            // A house linked to the owner's own Octorate account keeps its calendar there: CasaZen publishes only for the houses it prepared.
            if (preparation is not null)
                steps.Add(new("calendar", CalendarStateOf(publications.GetValueOrDefault(OctorateLinkActivation.PublicationIdOf(preparation.Id)))));
            steps.Add(new("bookings", link?.BookingsImportedThrough is null ? OctorateSyncStates.Pending : OctorateSyncStates.Done));

            var message = messages.GetValueOrDefault(propertyId);
            var messageState = link is null ? null
                : message?.LastError == OtaMessageSyncErrorCodes.ChatNotLicensed ? "chatNotLicensed"
                : message?.LastError is not null ? OctorateSyncStates.Failed
                : message?.InitialImportCompletedAt is not null || message?.LastRecentPassAt is not null ? "active"
                : OctorateSyncStates.Pending;
            views[propertyId] = new OctorateSyncView(steps.All(step => step.State == OctorateSyncStates.Done), steps, messageState);
        }
        return views;
    }

    // Octorate accepting the bulk write is the end of the publication: its process API states no status of success (OctorateCalendarOptions).
    private static string CalendarStateOf(CalendarChangeState? state) => state switch
    {
        CalendarChangeState.Sent or CalendarChangeState.Confirmed => OctorateSyncStates.Done,
        CalendarChangeState.Failed or CalendarChangeState.PartiallySent => OctorateSyncStates.Failed,
        _ => OctorateSyncStates.Pending,
    };

    internal async Task RequireLinkedAsync(Guid orgId, Guid[] properties, CancellationToken ct)
    {
        var linked = await ConfirmedListings(orgId)
            .Where(m => m.PropertyId.HasValue && properties.Contains(m.PropertyId.Value)
                && m.OctorateProductId != null && m.OctorateProductId != "")
            .Select(m => m.PropertyId).Distinct().CountAsync(ct);
        if (linked != properties.Length)
            throw new DomainConflictException(MarketplaceActivationErrorCodes.PropertyNotLinked, "MarketplacePropertyNotLinked");
    }

    private IQueryable<OctorateListingMapping> ConfirmedListings(Guid orgId)
    {
        var environment = OctorateEnvironments.Of(host);
        return from m in db.OctorateListingMappings.AsNoTracking()
               join c in db.OctorateConnections.AsNoTracking() on m.ConnectionId equals c.Id
               where m.OrgId == orgId && c.OrgId == orgId && c.Environment == environment
                   && c.Status == OctorateConnectionStatus.Connected && m.Status == OctorateMappingStatus.Confirmed
                   && m.OctorateAccommodationId != ""
               select m;
    }

    private Task<Property> PropertyAsync(HostScope scope, Guid propertyId, bool track, CancellationToken ct)
    {
        var query = db.Properties.Where(p => p.Id == propertyId && p.OrgId == scope.OrgId && p.RentalMode == RentalMode.Short).InScope(scope);
        return FindAsync(track ? query : query.AsNoTracking(), ct);
    }

    private static async Task<Property> FindAsync(IQueryable<Property> query, CancellationToken ct) =>
        await query.SingleOrDefaultAsync(ct) ?? throw new NotFoundException("Property not found") { Code = "property_not_found", MessageKey = "PropertyNotFound" };

    private static DomainConflictException Invalid(string code) => new(code, "PropertyActivationServicesUnavailable");
}
