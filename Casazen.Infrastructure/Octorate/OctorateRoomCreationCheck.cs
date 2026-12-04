using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Octorate;

public sealed record OctorateRoomCreationCheckResult(string Outcome, int? RoomsBefore = null, int? RoomsAfter = null,
    string? ObservedProductId = null, int? PostStatusCode = null, string? PostedProductId = null, string? PostErrorType = null,
    string? PostMessage = null, DateTime? AttemptedAt = null, int? ReadStatusCode = null, string? ReadError = null, string? RequestId = null,
    string? PartnerRoomsPermission = null);

public sealed class OctorateRoomCreationCheck(AppDbContext db, OctorateApiClient api, IOctorateOrgScope scope,
    IConfiguration configuration, IOptions<OctorateOptions> options, IHostEnvironment host, TimeProvider clock)
{
    public const string PreparationSetting = "Octorate:RoomCreationCheckPreparationId";
    private const string Tenant = AppDbContext.TenantQueryFilter;

    [AutomaticRetry(Attempts = 0)]
    public async Task<OctorateRoomCreationCheckResult> RunAsync(Guid preparationId, CancellationToken ct)
    {
        if (OctorateEnvironments.Of(host) != OctorateEnvironment.Test || preparationId == Guid.Empty
            || !Guid.TryParse(configuration[PreparationSetting], out var selected) || selected != preparationId)
            return new("NotEnabledForPreparation");

        var connections = db.OctorateConnections.IgnoreQueryFilters([Tenant]);
        var mappings = db.OctorateListingMappings.IgnoreQueryFilters([Tenant]);
        var rows = db.OctoratePreparations.IgnoreQueryFilters([Tenant]).Where(r => r.Id == preparationId
            && r.Environment == OctorateEnvironment.Test && r.Status == OctoratePreparationStatus.WaitingForLicense
            && r.AccommodationVerifiedAt != null && r.VerifiedLicenseTier == "ENTERPRISE" && r.VerifiedRoomsLimit == 0
            && r.InventoryRoomCount == 0 && r.ErrorCode == "octorate_preparation_license_inactive" && r.EncryptedRefreshToken != null
            && r.AccommodationId != null && r.ProductSelectionId == null
            && !(from m in mappings
                 join connection in connections on m.ConnectionId equals connection.Id
                 where connection.Environment == r.Environment && m.Status == OctorateMappingStatus.Confirmed
                     && (m.OctorateAccommodationId == r.AccommodationId || (m.OrgId == r.OrgId && m.PropertyId == r.PropertyId))
                 select m.Id).Any()
            && !connections.Any(c => c.Environment == r.Environment && c.OrgId == r.OrgId
                && (c.HasManagedConsent || !c.UsesMasterAccount)));
        var batchId = await rows.Select(r => (Guid?)r.BatchId).SingleOrDefaultAsync(ct);
        if (batchId is null)
            return new("PreparationNotEligible");

        // The normal verifier uses this same lock for its inventory check, room write and mapping.
        await using var batchLock = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(db,
            PostgresAdvisoryLocks.Scope.PropertyPreparation, batchId.Value.ToString("N"), ct);
        if (batchLock is null)
            return new("PreparationBusy");

        var target = await (from r in rows
                            join p in db.Properties.IgnoreQueryFilters([Tenant]) on new { r.OrgId, r.PropertyId } equals new { p.OrgId, PropertyId = p.Id }
                            where r.BatchId == batchId && p.IsActive && p.PublishedOnSite && p.RentalMode == RentalMode.Short
                            select new { r.OrgId, r.AccommodationId, r.ProductCreationRequestedAt, p.Name, p.MaxGuests, p.Bedrooms, p.Beds, p.Bathrooms }).SingleOrDefaultAsync(ct);
        if (target?.AccommodationId is not { Length: > 0 } id || string.IsNullOrWhiteSpace(target.Name) || target.MaxGuests < 1)
            return new("PreparationNotEligible");
        if (target.ProductCreationRequestedAt is { } previous)
            return new("AlreadyAttempted", AttemptedAt: previous);

        using var preparation = scope.UsePreparation(target.OrgId, id);
        var reading = "ReadPlatformConfiguration";
        string? roomsPermission;
        try
        {
            var platform = await api.GetPlatformConfigurationAsync(ct);
            roomsPermission = platform.RoomsPermission;
            OctorateEnvironments.EnsureMatches(OctorateEnvironments.ExpectedApiEnvironment(OctorateEnvironment.Test, options.Value.AllowProductionApiInTest), platform);
            reading = "ReadAccommodation";
            var detail = await api.GetPropertyAsync(id, ct);
            if (detail.Id != id || !string.Equals(detail.Name?.Trim(), target.Name.Trim(), StringComparison.OrdinalIgnoreCase)
                || (detail.BillingNetworkName is { } network && network != options.Value.BillingNetworkName))
                return new("AccommodationMismatch");
            reading = "ReadLicense";
            var license = await api.GetAccommodationLicenseAsync(id, ct);
            if (!string.Equals(license.Tier, "ENTERPRISE", StringComparison.OrdinalIgnoreCase) || license.RoomsLimit != 0)
                return new("LicenseChanged");
            reading = "ReadInventory";
            var before = await api.GetRoomsAsync(id, ct);
            if (before.Length != 0)
                return new("InventoryAlreadyExists", RoomsBefore: BaseRoomIds(before).Length);
        }
        catch (OctorateException ex)
        {
            return new(reading, ReadStatusCode: ex.FromPropertyRefresh ? null : ex.OctorateStatusCode, ReadError: SafeFailure(ex));
        }

        var room = new OctorateRoomCreate
        {
            Name = target.Name,
            RateNames = new Dictionary<string, string> { ["IT"] = target.Name },
            Adults = target.MaxGuests,
            Bedrooms = target.Bedrooms,
            Beds = target.Beds ?? target.MaxGuests,
            Bathrooms = target.Bathrooms,
        };
        // PostgreSQL stores microseconds. The reported value can be used to compare and clear this exact marker.
        var now = clock.GetUtcNow().UtcDateTime;
        var attemptedAt = now.AddTicks(-(now.Ticks % 10));
        var marked = await rows.Where(r => r.OrgId == target.OrgId && r.BatchId == batchId && r.AccommodationId == id && r.ProductCreationRequestedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.ProductCreationRequestedAt, attemptedAt), ct);
        if (marked != 1)
            return new("PreparationChanged", RoomsBefore: 0);

        var result = new OctorateRoomCreationCheckResult("InventoryAfterPostUnknown", RoomsBefore: 0, AttemptedAt: attemptedAt,
            PartnerRoomsPermission: roomsPermission);
        try
        {
            var post = await api.CreateUnpublishedRoomForVerificationAsync(id, room, ct);
            result = result with { PostStatusCode = post.StatusCode, PostedProductId = post.ProductId, PostErrorType = post.ErrorType, PostMessage = post.Message, RequestId = post.RequestId };
        }
        catch (Exception ex)
        {
            // Never assume a write failed just because its response, or the worker's cancellation token, was lost.
            result = result with { PostErrorType = SafeFailure(ex) };
        }

        using var readback = new CancellationTokenSource(TimeSpan.FromSeconds(45), clock);
        try
        {
            var ids = BaseRoomIds(await api.GetRoomsAsync(id, readback.Token));
            var observed = ids.Contains(result.PostedProductId, StringComparer.Ordinal) ? result.PostedProductId : ids.Length == 1 ? ids[0] : null;
            var outcome = ids.Length != 0 ? "RoomObserved" : "NoRoomObserved";
            return result with { Outcome = outcome, RoomsAfter = ids.Length, ObservedProductId = observed is { Length: > 0 and <= 19 } && observed.All(char.IsAsciiDigit) ? observed : null };
        }
        catch (Exception ex)
        {
            return result with { ReadStatusCode = ex is OctorateException { FromPropertyRefresh: false } read ? read.OctorateStatusCode : null, ReadError = SafeFailure(ex) };
        }
    }

    private static string[] BaseRoomIds(OctorateRoom[] inventory) => inventory.Where(room => room.IsRoom).Select(room => room.Id).Distinct().ToArray();

    private static string SafeFailure(Exception ex) => ex switch
    {
        OctorateException failure => failure.Code,
        OperationCanceledException => "cancelled_or_timed_out",
        HttpRequestException => "transport_failure",
        _ => "unexpected_failure",
    };
}
