using Casazen.Core.Utilities;

namespace Casazen.Core.Agents;

public static class AgentSchedule
{
    /// <summary>The next moment after <paramref name="afterUtc"/> on the clock of Rome. <paramref name="days"/> go from 1 (Monday) to 7; none means every day.</summary>
    public static DateTime Next(IReadOnlyCollection<int> days, TimeOnly time, DateTime afterUtc)
    {
        ArgumentNullException.ThrowIfNull(days);

        var today = DateOnly.FromDateTime(RomeCalendar.ToRome(afterUtc).DateTime);
        for (var ahead = 0; ahead <= 8; ahead++)
        {
            var date = today.AddDays(ahead);
            var day = date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;
            if (days.Count > 0 && !days.Contains(day))
                continue;

            var moment = RomeCalendar.ToUtc(date, time, RomeCalendar.TimeZone);
            if (moment > afterUtc)
                return moment;
        }

        throw new ArgumentException("No day of the week is between 1 and 7.", nameof(days));
    }
}
