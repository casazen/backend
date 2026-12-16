using Casazen.Core.Entities;
using Casazen.Core.Utilities;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Services;

internal static class ArrivalAccessRules
{
    public static DateTime StartsAt(Booking booking) =>
        RomeCalendar.ToUtc(DateOnly.FromDateTime(booking.CheckInDate),
            booking.Property.CheckInFrom ?? BookingFlowRules.FallbackCheckInTime, RomeCalendar.ZoneOf(booking.Property.Timezone));

    public static DateOnly LocalDate(Booking booking, DateTime utc) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, RomeCalendar.ZoneOf(booking.Property.Timezone)));
}
