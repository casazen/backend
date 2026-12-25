namespace Casazen.Core.Agents.Improvement;

/// <summary>One time something could go wrong, whether it did or not.</summary>
public sealed record AgentCircumstance(int? Weekday, Guid? SupplierId);

/// <summary>What the cases of a lesson have in common: «Anna, on Sundays, five times out of six».</summary>
public sealed record AgentLessonPattern(int Hits, int Total, int? Weekday, Guid? SupplierId)
{
    public const int MinCases = 3;

    /// <param name="hits">The times it went wrong.</param>
    /// <param name="all">Every time it could, those included.</param>
    public static AgentLessonPattern Find(IReadOnlyList<AgentCircumstance> hits, IReadOnlyList<AgentCircumstance> all)
    {
        ArgumentNullException.ThrowIfNull(hits);
        ArgumentNullException.ThrowIfNull(all);

        var (left, cases) = (hits, all);
        var supplier = Shared(left, cases, circumstance => circumstance.SupplierId);
        if (supplier is not null)
            (left, cases) = (Only(left, supplier), Only(cases, supplier));

        var weekday = Shared(left, cases, circumstance => circumstance.Weekday);
        if (weekday is not null)
            (left, cases) = ([.. left.Where(one => one.Weekday == weekday)], [.. cases.Where(one => one.Weekday == weekday)]);

        return new AgentLessonPattern(left.Count, Math.Max(left.Count, cases.Count), weekday, supplier);

        static IReadOnlyList<AgentCircumstance> Only(IReadOnlyList<AgentCircumstance> from, Guid? supplier) => [.. from.Where(one => one.SupplierId == supplier)];
    }

    // Two thirds of the mistakes, and more often than elsewhere: if it goes wrong the same way every day, the day explains nothing.
    private static TValue? Shared<TValue>(IReadOnlyList<AgentCircumstance> hits, IReadOnlyList<AgentCircumstance> all, Func<AgentCircumstance, TValue?> of)
        where TValue : struct
    {
        var most = hits.Where(one => of(one) is not null).GroupBy(one => of(one)!.Value).OrderByDescending(group => group.Count()).FirstOrDefault();
        if (most is null || most.Count() < MinCases || most.Count() * 3 < hits.Count * 2)
            return null;

        var value = most.Key;
        var with = all.Count(one => EqualityComparer<TValue?>.Default.Equals(of(one), value));
        var without = all.Count - with;
        var missedWithout = hits.Count - most.Count();
        return without == 0 || (double)most.Count() / Math.Max(1, with) > (double)missedWithout / without ? value : null;
    }
}
