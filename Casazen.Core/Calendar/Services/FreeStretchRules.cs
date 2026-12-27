using Casazen.Core.Services;

namespace Casazen.Core.Calendar.Services;

/// <param name="Free">Not taken and on sale.</param>
/// <param name="MinNights">The minimum stay in force for who arrives on the night.</param>
public readonly record struct StretchNight(DateOnly Date, bool Free, int MinNights);

/// <param name="IsGap">Closed on both sides, so no stay can be longer than the stretch.</param>
/// <param name="TooShort">A gap where no arrival leaves the nights its minimum stay asks for: nobody can book it.</param>
public sealed record FreeStretch(DateOnly From, DateOnly To, bool IsGap, bool TooShort)
{
    public int Nights => To.DayNumber - From.DayNumber + 1;
}

public static class FreeStretchRules
{
    // A stretch still free this far from the period is not a hole between two stays: it is a house with free weeks, and its minimum stay is a choice.
    public const int LookAround = 30;

    public static (DateOnly From, DateOnly To) Around(DateOnly from, DateOnly to, DateOnly today)
    {
        var back = from.DayNumber - LookAround <= today.DayNumber ? today : from.AddDays(-LookAround);
        return (back, to.AddDays(LookAround));
    }

    public static IReadOnlyList<FreeStretch> Of(IReadOnlyList<StretchNight> nights, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(nights);
        if (nights.Count == 0)
            return [];

        var (first, last) = (nights[0].Date, nights[^1].Date);
        var minimum = nights.ToDictionary(night => night.Date, night => night.MinNights);
        return
        [
            .. CalendarChangePeriods.Runs(nights.Where(night => night.Free), night => night.Date, _ => true).Select(run =>
            {
                // Nobody arrives in the past: today closes a stretch as a taken night does. One that reaches the end of what was read may go on, so it is never called a gap.
                var isGap = (run.From > first || first <= today) && run.To < last;
                var tooShort = isGap && Enumerable.Range(0, run.Nights).All(spent => DayRuleStayChecks.MinNightsNotMet(run.Nights - spent, null, minimum[run.From.AddDays(spent)]) is not null);
                return new FreeStretch(run.From, run.To, isGap, tooShort);
            }),
        ];
    }
}
