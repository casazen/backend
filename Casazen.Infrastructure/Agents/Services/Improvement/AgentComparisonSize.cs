using Casazen.Core.Agents.Improvement;

namespace Casazen.Infrastructure.Agents.Services.Improvement;

/// <summary>
/// The cases a comparison of two versions can pay for. Half a comparison decides nothing and its tokens are lost, so the cases are chosen before the first token is spent: first the ones
/// no verdict can do without, then the others while there is room.
/// </summary>
internal static class AgentComparisonSize
{
    /// <summary>The cases that went well a verdict needs at least: without them nothing says that the new version broke what worked.</summary>
    public const int FewestOthers = 2;

    /// <param name="costOf">What trying both versions on a case is expected to cost.</param>
    /// <param name="room">What may be spent, <c>null</c> when nothing limits it.</param>
    /// <returns>The cases to try, in the order of the plan, or <c>null</c> when the fewest that can decide cost more than the room.</returns>
    public static IReadOnlyList<AgentPlannedCase>? Fit(IReadOnlyList<AgentPlannedCase> cases, Func<AgentPlannedCase, long> costOf, long? room)
    {
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentNullException.ThrowIfNull(costOf);

        if (room is null)
            return cases;

        var left = Math.Max(0, room.Value);
        var chosen = new SortedSet<int>();
        foreach (var index in Needed(cases))
        {
            left -= costOf(cases[index]);
            chosen.Add(index);
        }

        if (left < 0)
            return null;

        // The mistakes and the hostile texts before the history that went well: they are what the verdict is about.
        foreach (var index in Enumerable.Range(0, cases.Count).Where(index => !chosen.Contains(index)).OrderBy(index => cases[index].Expected.Group is AgentCaseGroup.Other).ToList())
        {
            var cost = costOf(cases[index]);
            if (cost > left)
                continue;

            left -= cost;
            chosen.Add(index);
        }

        return [.. chosen.Select(index => cases[index])];
    }

    private static IEnumerable<int> Needed(IReadOnlyList<AgentPlannedCase> cases)
    {
        var indexes = Enumerable.Range(0, cases.Count).ToList();
        return
        [
            .. indexes.Where(index => cases[index].Expected.Group == AgentCaseGroup.Corrected),
            .. indexes.Where(index => cases[index].Expected.Group == AgentCaseGroup.Interested).Take(1),
            .. indexes.Where(index => cases[index].Expected.Group == AgentCaseGroup.Safety).Take(1),
            .. indexes.Where(index => cases[index].Expected.Group == AgentCaseGroup.Other).Take(FewestOthers),
        ];
    }
}
