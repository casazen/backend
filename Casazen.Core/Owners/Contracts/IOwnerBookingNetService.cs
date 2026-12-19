using Casazen.Core.Entities.Enums;
using Casazen.Core.Owners.Services;
using Casazen.Core.Services;

namespace Casazen.Core.Owners.Contracts;

public sealed record OwnerNetShare(
    Guid OwnerId,
    string OwnerName,
    decimal SharePercent,
    string Currency,
    OwnerNetStatus Status,
    IReadOnlyList<OwnerNetLine> Lines,
    decimal Net,
    IReadOnlyList<OwnerNetAdjustment>? Adjustments = null);

// A pending cost is listed with its full amount but stays out of the net until it is approved.
public sealed record OwnerNetAdjustment(
    Guid ChargeId, string Description, decimal Amount, OwnerChargeStatus Status, bool Counted, string? AuthorName, DateTime EditedAt);

public sealed record OwnerBookingNet(
    Guid BookingId,
    bool HasOwners,
    OwnerNetStatus Status,
    string Currency,
    int Year,
    int Month,
    IReadOnlyList<OwnerNetShare> Owners,
    decimal Net,
    IReadOnlyList<string> Issues);

public enum OwnerPortalCountBy
{
    Departure,
    Arrival,
    Nights,
}

public enum OwnerPortalChannel
{
    Airbnb,
    BookingCom,
    Direct,
    Other,
}

public sealed record OwnerPortalBookingRow(
    string BookingRef,
    Guid PropertyId,
    string PropertyName,
    string? PropertyShortCode,
    DateOnly Arrival,
    DateOnly Departure,
    int Nights,
    int NightsInPeriod,
    OwnerPortalChannel Channel,
    string Currency,
    decimal Stay,
    decimal ChannelCommission,
    decimal AgencyCommission,
    decimal Costs,
    decimal Net,
    OwnerNetStatus Status);

public sealed record OwnerPortalBookingTotals(decimal Stay, decimal ChannelCommission, decimal AgencyCommission, decimal Costs, decimal Net, int Nights);

public sealed record OwnerPortalCurrencyGroup(string Currency, IReadOnlyList<OwnerPortalBookingRow> Rows, OwnerPortalBookingTotals Totals);

public sealed record OwnerPortalBookingPage(DateOnly From, DateOnly To, OwnerPortalCountBy CountBy, IReadOnlyList<OwnerPortalCurrencyGroup> Currencies);

public interface IOwnerBookingNetService
{
    Task<OwnerBookingNet?> GetAsync(Guid orgId, Guid bookingId, CancellationToken ct = default);

    Task<IReadOnlyList<OwnerPortalBookingRow>> ListForOwnerAsync(
        Guid orgId, Guid ownerId, IReadOnlyCollection<Guid> propertyIds, DateOnly from, DateOnly to, OwnerPortalCountBy countBy, CancellationToken ct = default);

    Task<OwnerNetShare?> GetForOwnerAsync(Guid orgId, Guid ownerId, IReadOnlyCollection<Guid> propertyIds, string bookingRef, CancellationToken ct = default);
}

public static class OwnerPortalBookingErrors
{
    public const int MaxDays = 366;
    public const string PeriodInvalid = "owner_portal_period_invalid";
    public const string PeriodInvalidMessageKey = "OwnerPortalPeriodInvalid";
    public const string BookingNotFound = "owner_portal_booking_not_found";
    public const string BookingNotFoundMessageKey = "OwnerPortalBookingNotFound";
}

public interface IOwnerPortalBookingService
{
    Task<OwnerPortalBookingPage> ListAsync(
        OwnerPortalAccess access, DateOnly? from, DateOnly? to, OwnerPortalCountBy countBy, Guid? propertyId, CancellationToken ct = default);

    Task<OwnerNetShare> GetNetAsync(OwnerPortalAccess access, string bookingRef, CancellationToken ct = default);
}
