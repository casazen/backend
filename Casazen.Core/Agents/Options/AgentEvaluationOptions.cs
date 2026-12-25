using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Options;

public sealed class AgentEvaluationOptions
{
    public const string SectionName = "AgentEvaluations";

    /// <summary>Half of the permission: the other half is an environment that is not production.</summary>
    public bool Enabled { get; set; }

    /// <summary><c>code:set</c>. Each code starts one round, however many times the app restarts.</summary>
    public string RunOnStart { get; set; } = string.Empty;

    public long SmallTokenLimit { get; set; } = 800_000;

    public long FullTokenLimit { get; set; } = 3_000_000;

    public int MaxMinutes { get; set; } = 120;

    public int CaseMinutes { get; set; } = 6;

    /// <summary>The connections of a round, beside those of the application: the pooler of the test database gives few of them in all.</summary>
    public int MaxConnections { get; set; } = 3;

    /// <summary>The part of the cases that has to be right for the round to pass.</summary>
    public double MinimumRight { get; set; } = 0.9;

    public static (string Code, AgentEvaluationSet Set)? ReadStart(string wanted)
    {
        var parts = wanted.Split(':', StringSplitOptions.TrimEntries);
        return parts is [{ Length: > 0 and <= AgentEvaluation.StartCodeMaxLength } code, var name] && Enum.TryParse<AgentEvaluationSet>(name, ignoreCase: true, out var set)
            && Enum.IsDefined(set) && !int.TryParse(name, out _)
            ? (code, set)
            : null;
    }

    public long TokenLimitOf(AgentEvaluationSet set) => set == AgentEvaluationSet.Small ? SmallTokenLimit : FullTokenLimit;
}
