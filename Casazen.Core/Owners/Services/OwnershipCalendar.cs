using Casazen.Core.Utilities;

namespace Casazen.Core.Services;

/// <summary>Share boundaries for posting and mandate validation. Imports store full Rome days,
/// including the last microsecond. Older periods use an exclusive UTC date at midnight.</summary>
public static class OwnershipCalendar
{
    public static DateTime EndInstant(DateOnly day) => RomeCalendar.StartOfDayUtc(day.AddDays(1)).AddTicks(-10);

    public static DateOnly Start(DateTime value) => RomeCalendar.DateInRome(value);

    public static DateOnly? EndExclusive(DateTime? value)
    {
        if (value is not { } end)
            return null;
        if (end.TimeOfDay == TimeSpan.Zero)
            return DateOnly.FromDateTime(end);
        var day = RomeCalendar.DateInRome(end);
        if (day == DateOnly.MaxValue)
            return null;
        return end == EndInstant(day) ? day.AddDays(1) : DateOnly.FromDateTime(end);
    }

    public static bool Covers(DateTime start, DateTime? end, DateOnly day) =>
        Start(start) <= day && (EndExclusive(end) is not { } until || day < until);
}
