using Casazen.Core.Services;

namespace Casazen.Core.GuestPortal;

public static class GuestExtraDefaultTime
{
    // One extra is shared by several homes: a default that is not earlier (or later) than this home's own time would not move the stay,
    // so the host still chooses the time when approving.
    public static TimeOnly? For(GuestHostExtra extra, TimeOnly? checkInFrom, TimeOnly? checkOutBy) =>
        extra.DefaultTime is not { } time ? null : extra.Calendar switch
        {
            GuestHostExtraCalendar.EarlyCheckIn when time < (checkInFrom ?? BookingFlowRules.FallbackCheckInTime) => time,
            GuestHostExtraCalendar.LateCheckOut when time > (checkOutBy ?? BookingFlowRules.FallbackCheckOutTime) => time,
            _ => null,
        };

    public static bool IsValid(GuestHostExtraCalendar calendar, TimeOnly? defaultTime) =>
        defaultTime is null || calendar != GuestHostExtraCalendar.None;
}
