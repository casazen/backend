using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Bookings.Services;

public sealed record AgreedStayTimes(TimeOnly Arrival, TimeOnly Departure, bool EarlyCheckIn, bool LateCheckOut)
{
    public static async Task<AgreedStayTimes> ForBookingAsync(
        AppDbContext db, Guid orgId, Guid bookingId, TimeOnly? checkInFrom, TimeOnly? checkOutBy, CancellationToken ct)
    {
        var orders = await ConfirmedTimes(db.GuestHostExtraOrders
            .Where(o => o.OrgId == orgId && o.BookingId == bookingId))
            .ToListAsync(ct);
        return Resolve(checkInFrom, checkOutBy, orders);
    }

    public static IQueryable<Agreement> ConfirmedTimes(IQueryable<GuestHostExtraOrder> orders) =>
        orders.AsNoTracking()
            .Where(o => o.Status == GuestHostExtraStatus.Paid || o.Status == GuestHostExtraStatus.Fulfilled)
            .Where(o => o.AgreedTime != null && o.AgreedCalendar != null)
            .Select(o => new Agreement(o.OrgId, o.BookingId, o.AgreedCalendar!.Value, o.AgreedTime!.Value));

    public static async Task<ILookup<(Guid OrgId, Guid BookingId), Agreement>> ForBookingsAsync(
        IQueryable<GuestHostExtraOrder> orders, IEnumerable<Guid> bookingIds, CancellationToken ct)
    {
        var ids = bookingIds.Distinct().ToArray();
        if (ids.Length == 0)
            return Enumerable.Empty<Agreement>().ToLookup(o => (o.OrgId, o.BookingId));

        return (await ConfirmedTimes(orders.Where(o => ids.Contains(o.BookingId))).ToListAsync(ct))
            .ToLookup(o => (o.OrgId, o.BookingId));
    }

    public static AgreedStayTimes Resolve(TimeOnly? checkInFrom, TimeOnly? checkOutBy, IEnumerable<Agreement> agreements)
    {
        var start = checkInFrom ?? BookingFlowRules.FallbackCheckInTime;
        var end = checkOutBy ?? BookingFlowRules.FallbackCheckOutTime;
        var arrival = start;
        var departure = end;
        foreach (var agreement in agreements)
        {
            if (agreement.Kind == GuestHostExtraCalendar.EarlyCheckIn && agreement.Time < arrival)
                arrival = agreement.Time;
            if (agreement.Kind == GuestHostExtraCalendar.LateCheckOut && agreement.Time > departure)
                departure = agreement.Time;
        }

        return new(arrival, departure, arrival < start, departure > end);
    }

    public TimeOnly RegistrationTime(string? expected) =>
        TimeOnly.TryParseExact(expected, "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var time) && time > Arrival ? time : Arrival;

    public DateTime RegistrationUtc(DateTime date, string? timezone, string? expected) =>
        RomeCalendar.ToUtc(DateOnly.FromDateTime(date), RegistrationTime(expected), RomeCalendar.ZoneOf(timezone));

    public DateTime ArrivalUtc(DateTime date, string? timezone) =>
        RomeCalendar.ToUtc(DateOnly.FromDateTime(date), Arrival, RomeCalendar.ZoneOf(timezone));

    public DateTime DepartureUtc(DateTime date, string? timezone) =>
        RomeCalendar.ToUtc(DateOnly.FromDateTime(date), Departure, RomeCalendar.ZoneOf(timezone));

    public sealed record Agreement(Guid OrgId, Guid BookingId, GuestHostExtraCalendar Kind, TimeOnly Time);
}
