using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;

namespace Casazen.Core.Agents;

/// <summary>Finds the habits in the counts of the database. Rules only: no AI decides what is a habit.</summary>
public static class AutomationPatternFinder
{
    private const int WeekDays = 7;

    public static IReadOnlyList<AutomationPattern> Find(IReadOnlyCollection<OperatorActionCount> counts, DateOnly today, AutomationSuggestionOptions options)
    {
        ArgumentNullException.ThrowIfNull(counts);
        ArgumentNullException.ThrowIfNull(options);

        var rows = counts.Select(count => new Row(count, OperatorActionConditions.Split(count.Conditions))).ToList();
        var weekly = rows
            .GroupBy(row => (row.Count.ActionCode, row.Count.SubjectType, row.SituationKey))
            .Select(group => Weekly([.. group], today, options))
            .OfType<AutomationPattern>()
            .ToList();
        var frequent = rows
            .Where(row => row.Count.Day > today.AddDays(-options.WindowDays))
            .GroupBy(row => (row.Count.ActionCode, row.Count.SubjectType, row.Count.Moment, Situation: string.Join(' ', OperatorActionConditions.WithoutDay(row.Situation))))
            .Select(group => Frequent([.. group], options))
            .OfType<AutomationPattern>()
            // «Ogni venerdì» says more than «cinque volte in un mese» about the same work.
            .Where(pattern => !weekly.Exists(other => other.ActionCode == pattern.ActionCode && OperatorActionConditions.WithoutDay(other.Situation).SequenceEqual(pattern.Situation, StringComparer.Ordinal)));
        return [.. weekly.Concat(frequent)];
    }

    private static AutomationPattern? Frequent(List<Row> rows, AutomationSuggestionOptions options)
    {
        var times = rows.Sum(row => row.Count.Times);
        var (choice, consistency) = ChoiceOf(rows);
        if (times < options.Count || rows.Select(row => row.Count.Day).Distinct().Count() < options.Days || !SaysSomething(rows[0], choice))
            return null;

        return consistency < options.Consistency
            ? null
            : Pattern(rows, rows[0].Count.Moment, choice, null, times, options.WindowDays, consistency) with { Situation = OperatorActionConditions.WithoutDay(rows[0].Situation) };
    }

    private static AutomationPattern? Weekly(List<Row> rows, DateOnly today, AutomationSuggestionOptions options)
    {
        var days = rows.Select(row => row.Count.Day).Where(day => day > today.AddDays(-WeekDays * (options.WeeksInARow + 1))).Distinct().ToList();

        // «La quarta domenica»: the day of the work is in the situation, and the choice may be made on any day of the week before.
        var stated = rows[0].Situation.FirstOrDefault(code => code.StartsWith(OperatorActionConditions.DayPrefix, StringComparison.Ordinal));
        if (stated is not null)
        {
            var weeks = InARow([.. days.Select(day => WeekOf(day)).Distinct().Order()], WeekOf(today), 1);
            return weeks < options.WeeksInARow ? null : Build(stated[OperatorActionConditions.DayPrefix.Length..], weeks, rows);
        }

        foreach (var sameDay in days.GroupBy(day => day.DayOfWeek).OrderByDescending(group => group.Count()).ThenBy(group => group.Key).Take(1))
        {
            // Who does it every day does it on Fridays too: a weekly job is done almost only on that day.
            if (sameDay.Count() < days.Count * options.Consistency)
                continue;

            var weeks = InARow([.. sameDay.Select(day => day.DayNumber).Order()], today.DayNumber, WeekDays);
            if (weeks >= options.WeeksInARow)
                return Build(AgentMemoryVocabulary.DayTopic(sameDay.Key), weeks, [.. rows.Where(row => row.Count.Day.DayOfWeek == sameDay.Key)]);
        }

        return null;

        AutomationPattern? Build(string weekday, int weeks, List<Row> matching)
        {
            var (choice, consistency) = ChoiceOf(matching);
            return consistency < options.Consistency || !SaysSomething(rows[0], choice) ? null : Pattern(matching, null, choice, weekday, weeks, weeks * WeekDays, consistency);
        }
    }

    // How many follow one another at this distance, up to today. The last one can be of the previous turn: this week's may still have to come.
    private static int InARow(IReadOnlyList<int> values, int now, int distance)
    {
        if (values.Count == 0 || now - values[^1] > distance)
            return 0;

        var length = 1;
        for (var index = values.Count - 1; index > 0 && values[index] - values[index - 1] == distance; index--)
            length++;
        return length;
    }

    // The first day of the calendar is a Monday: whole weeks from there are the weeks from Monday to Sunday.
    private static int WeekOf(DateOnly day) => day.DayNumber / WeekDays;

    private static (string? Choice, decimal Consistency) ChoiceOf(List<Row> rows)
    {
        var all = rows.Sum(row => row.Count.Times);
        var most = rows.GroupBy(row => row.Choice).Select(group => (Choice: group.Key, Times: group.Sum(row => row.Count.Times))).OrderByDescending(group => group.Times).ThenBy(group => group.Choice, StringComparer.Ordinal).First();
        return (most.Choice, (decimal)most.Times / all);
    }

    // Everybody writes to guests every day: that is the job, not a habit. It becomes one when the situation or the text is always the same.
    private static bool SaysSomething(Row row, string? choice) => row.Count.ActionCode switch
    {
        OperatorActionCodes.MessageSend => row.Situation.Count > 0 || choice?.StartsWith(OperatorActionConditions.ChoiceTemplate, StringComparison.Ordinal) == true,
        OperatorActionCodes.DraftApprove => choice == OperatorActionConditions.ChoiceAsWritten,
        _ => true,
    };

    private static AutomationPattern Pattern(List<Row> rows, string? moment, string? choice, string? weekday, int count, int windowDays, decimal consistency)
    {
        var houses = rows.Select(row => row.Count.PropertyId).Distinct().ToList();
        var first = rows[0];
        return new AutomationPattern(
            first.Count.ActionCode, first.Count.SubjectType, moment, first.Situation, choice, weekday, houses is [{ } only] ? only : null, count, windowDays, Math.Round(consistency, 4));
    }

    private sealed record Row(OperatorActionCount Count, IReadOnlyList<string> Situation, string? Choice)
    {
        public Row(OperatorActionCount count, (IReadOnlyList<string> Situation, string? Choice) conditions)
            : this(count, conditions.Situation, conditions.Choice)
        {
        }

        public string SituationKey { get; } = string.Join(' ', Situation);
    }
}
