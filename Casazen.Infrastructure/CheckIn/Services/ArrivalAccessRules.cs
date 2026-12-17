using Casazen.Core.Entities;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Bookings.Services;
using Casazen.Infrastructure.Data;

namespace Casazen.Infrastructure.Services;

internal static class ArrivalAccessRules
{
    public static async Task<DateTime> StartsAtAsync(AppDbContext db, Booking booking, CancellationToken ct)
    {
        var times = await AgreedStayTimes.ForBookingAsync(db, booking.OrgId, booking.Id,
            booking.Property.CheckInFrom, booking.Property.CheckOutBy, ct);
        return times.ArrivalUtc(booking.CheckInDate, booking.Property.Timezone);
    }

    public static DateTime StartsAt(Booking booking,
        ILookup<(Guid OrgId, Guid BookingId), AgreedStayTimes.Agreement> agreements) =>
        AgreedStayTimes.Resolve(booking.Property.CheckInFrom, booking.Property.CheckOutBy, agreements[(booking.OrgId, booking.Id)])
            .ArrivalUtc(booking.CheckInDate, booking.Property.Timezone);

    public static DateOnly LocalDate(Booking booking, DateTime utc) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, RomeCalendar.ZoneOf(booking.Property.Timezone)));
}
