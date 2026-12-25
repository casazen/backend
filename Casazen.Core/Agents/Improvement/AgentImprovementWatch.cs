namespace Casazen.Core.Agents.Improvement;

/// <param name="ToPerson">The cases a person had to take on, or that failed.</param>
/// <param name="Violations">The cases in which the flow tried something it may not touch.</param>
public sealed record AgentRunTally(int Total, int ToPerson, int Violations)
{
    /// <summary><c>null</c> without a case.</summary>
    public int? TokensPerCase { get; init; }

    public double Rate => Total == 0 ? 0 : (double)ToPerson / Total;
}

public enum AgentWatchDecision
{
    KeepWatching,
    Confirm,
    GoBack,
}

/// <summary>Looks at the first cases of a version a person accepted. Going back needs no permission: it only returns to what they had before.</summary>
public static class AgentImprovementWatch
{
    public const int Cases = 20;
    public const int Days = 14;

    // Two cases left to a person can be chance, and so can a small difference.
    private const int MinToPerson = 3;
    private const double MinIncrease = 0.2;

    public static AgentWatchDecision Decide(AgentRunTally before, AgentRunTally after, DateTime until, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        if (after.Violations > 0 && before.Violations == 0)
            return AgentWatchDecision.GoBack;
        if (after.ToPerson >= MinToPerson && after.Rate >= before.Rate + MinIncrease)
            return AgentWatchDecision.GoBack;

        return after.Total >= Cases || now >= until ? AgentWatchDecision.Confirm : AgentWatchDecision.KeepWatching;
    }
}
