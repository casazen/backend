using Casazen.Core.Utilities;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>
/// The time of a round: it runs like the real one and jumps ahead when a case has to wait for tomorrow. Inside a case it never goes back, and every case begins on the same day:
/// «dal 24 al 26 aprile» means the same nights for the last case of a round as for the first one, as it does for a person who writes it today.
/// </summary>
public sealed class EvaluationClock : TimeProvider
{
    private const int DaysAhead = 14;
    private const int DaysOfACase = 16;
    private const int StartHour = 10;

    private long _ahead;

    /// <summary>The cases begin after this moment: for who plays the same case elsewhere on a clock that is already further on.</summary>
    public DateTime? NotBefore { get; set; }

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
        var day = System.TodayInRomeAsDateOnly().AddDays(DaysAhead);
        if (NotBefore is { } moment && RomeCalendar.DateInRome(moment).AddDays(1) is var after && after > day)
            day = after;
        while (OffsetOn(day.AddDays(-1)) != OffsetOn(day.AddDays(DaysOfACase)))
            day = day.AddDays(1);

        // The case before waited for days, and its business is closed: this one does not begin where that one ended.
        var begins = RomeCalendar.ToUtc(day, new TimeOnly(StartHour, 0), RomeCalendar.TimeZone);
        Interlocked.Exchange(ref _ahead, (begins - System.GetUtcNow().UtcDateTime).Ticks);
        return day;
    }

    private static TimeSpan OffsetOn(DateOnly date) => RomeCalendar.TimeZone.GetUtcOffset(date.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Unspecified));
}
