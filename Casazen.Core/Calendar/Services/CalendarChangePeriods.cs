using Casazen.Core.Services;

namespace Casazen.Core.Calendar.Services;

public readonly record struct NightRun<TValue>(DateOnly From, DateOnly To, TValue Value)
{
    public int Nights => To.DayNumber - From.DayNumber + 1;
}

public static class CalendarChangePeriods
{
    public static IReadOnlyList<NightRun<TValue>> Runs<TNight, TValue>(IEnumerable<TNight> nights, Func<TNight, DateOnly> date, Func<TNight, TValue> value)
    {
        ArgumentNullException.ThrowIfNull(nights);
        ArgumentNullException.ThrowIfNull(date);
        ArgumentNullException.ThrowIfNull(value);

        var runs = new List<NightRun<TValue>>();
        foreach (var night in nights)
        {
            var (day, its) = (date(night), value(night));
            if (runs.Count > 0 && runs[^1] is var open && open.To.AddDays(1) == day && EqualityComparer<TValue>.Default.Equals(open.Value, its))
                runs[^1] = open with { To = day };
            else
                runs.Add(new NightRun<TValue>(day, day, its));
        }

        return runs;
    }

    /// <summary>The periods that hold these nights and no other, as few as possible, so the channel manager receives as few changes as possible.</summary>
    public static IReadOnlyList<(DateOnly From, DateOnly To, IReadOnlySet<DayOfWeek>? Days)> Widest(IEnumerable<DateOnly> nights)
    {
        ArgumentNullException.ThrowIfNull(nights);

        var dates = nights.ToHashSet();
        if (dates.Count == 0)
            return [];

        var (first, last) = (dates.Min(), dates.Max());
        var span = last.DayNumber - first.DayNumber + 1;
        var days = dates.Select(date => date.DayOfWeek).ToHashSet();
        if (Enumerable.Range(0, span).Select(first.AddDays).Where(date => days.Contains(date.DayOfWeek)).All(dates.Contains))
            return [(first, last, days.Count == 7 || dates.Count == span ? null : days)];

        // Nights nobody asked about may sit in between: they end a run, so they are never written.
        return [.. Runs(dates.Order(), date => date, _ => true).Select(run => (run.From, run.To, (IReadOnlySet<DayOfWeek>?)null))];
    }

    // The same change on the same nights of more houses is one change of the calendar, as it is for a person.
    public static IEnumerable<CalendarChangeRequest> Together(IEnumerable<CalendarChangeRequest> all)
    {
        ArgumentNullException.ThrowIfNull(all);

        return all
            .GroupBy(change => (change.From, change.To, Days: change.DaysOfWeek is null ? string.Empty : string.Join(',', change.DaysOfWeek.Order()), change.Patch))
            .Select(group => group.First() with { PropertyIds = [.. group.SelectMany(change => change.PropertyIds)] });
    }
}
