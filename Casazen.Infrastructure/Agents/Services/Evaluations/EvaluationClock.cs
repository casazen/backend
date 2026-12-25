using Casazen.Core.Utilities;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>The time of a round: it runs like the real one and jumps ahead when a case has to wait for tomorrow. It never goes back.</summary>
public sealed class EvaluationClock : TimeProvider
{
    private const int DaysAhead = 14;
    private const int DaysOfACase = 16;
    private const int StartHour = 10;

    private long _ahead;

    public DateTime Now => GetUtcNow().UtcDateTime;

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow().AddTicks(Interlocked.Read(ref _ahead));

    public void MoveTo(DateTime utc)
    {
        var missing = utc - Now;
        if (missing > TimeSpan.Zero)
            Interlocked.Add(ref _ahead, missing.Ticks);
    }

    /// <summary>Ten in the morning of a day still to come, away from the nights the clocks change: the hours of a case are counted on one offset.</summary>
    public DateOnly BeginDay()
    {
        var today = System.TodayInRomeAsDateOnly().AddDays(DaysAhead);
        var day = this.TodayInRomeAsDateOnly().AddDays(1) is var tomorrow && tomorrow > today ? tomorrow : today;
        while (OffsetOn(day.AddDays(-1)) != OffsetOn(day.AddDays(DaysOfACase)))
            day = day.AddDays(1);
        MoveTo(RomeCalendar.ToUtc(day, new TimeOnly(StartHour, 0), RomeCalendar.TimeZone));
        return day;
    }

    private static TimeSpan OffsetOn(DateOnly date) => RomeCalendar.TimeZone.GetUtcOffset(date.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Unspecified));
}
