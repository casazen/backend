using Casazen.Core.Entities.Enums;
using Casazen.Core.Utilities;

namespace Casazen.Core.Routines.Services;

public sealed record StayTriggerClock(
    DateOnly CheckIn,
    DateOnly CheckOut,
    TimeOnly? CheckInFrom,
    TimeOnly? CheckOutBy,
    TimeZoneInfo Zone,
    bool Arrived,
    bool Departed,
    DateTime? ArrivedAtUtc = null,
    DateTime? BookedAtUtc = null);

public static class RoutineStayTiming
{
    // The emitter runs every few minutes and the routine after it: within this lag a trigger that is due has not done its work yet.
    public static readonly TimeSpan RunLag = TimeSpan.FromHours(1);

    // A property without a check-in or check-out time counts the start of the day in its zone, as the time triggers do.
    public static DateTime DueAtUtc(bool checkIn, bool before, int offsetHours, DateOnly date, TimeOnly? time, TimeZoneInfo zone) =>
        RomeCalendar.ToUtc(date, time ?? TimeOnly.MinValue, zone).AddHours(before ? -offsetHours : offsetHours);

    // The events every stay goes through. The others (a payment, a review, a change) may never come, and their silence says nothing.
    public static bool ComesForEveryStay(RoutineEventType eventType) => eventType
        is RoutineEventType.BookingNew or RoutineEventType.BookingConfirmed
        or RoutineEventType.BeforeCheckin or RoutineEventType.AfterCheckin
        or RoutineEventType.BeforeCheckout or RoutineEventType.AfterCheckout
        or RoutineEventType.CheckinOccurred or RoutineEventType.CheckoutOccurred;

    public static bool StillToRun(RoutineEventType eventType, int? offsetHours, StayTriggerClock stay, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(stay);
        return eventType switch
        {
            RoutineEventType.BookingNew or RoutineEventType.BookingConfirmed => nowUtc < stay.BookedAtUtc + RunLag,
            RoutineEventType.BeforeCheckin => Ahead(true, true),
            RoutineEventType.AfterCheckin => Ahead(true, false),
            RoutineEventType.BeforeCheckout => Ahead(false, true),
            RoutineEventType.AfterCheckout => Ahead(false, false),
            RoutineEventType.CheckinOccurred => !stay.Departed && (stay.Arrived ? nowUtc < stay.ArrivedAtUtc + RunLag : !DayOver(stay.CheckIn)),
            RoutineEventType.CheckoutOccurred => !stay.Departed && !DayOver(stay.CheckOut),
            _ => false,
        };

        // Nobody recorded the arrival or the departure on its day: the event may never come, and waiting for it would hide the work.
        bool DayOver(DateOnly day) => nowUtc >= RomeCalendar.ToUtc(day.AddDays(1), TimeOnly.MinValue, stay.Zone);

        bool Ahead(bool checkIn, bool before) =>
            offsetHours is { } offset
            && nowUtc < DueAtUtc(checkIn, before, offset, checkIn ? stay.CheckIn : stay.CheckOut, checkIn ? stay.CheckInFrom : stay.CheckOutBy, stay.Zone) + RunLag;
    }
}
