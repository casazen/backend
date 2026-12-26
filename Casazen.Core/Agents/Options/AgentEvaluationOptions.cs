using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Options;

public sealed class AgentEvaluationOptions
{
    public const string SectionName = "AgentEvaluations";

    /// <summary>Half of the permission: the other half is an environment that is not production.</summary>
    public bool Enabled { get; set; }

    /// <summary><c>code:set</c>, where the set can be a whole <see cref="AgentEvaluationSelection"/>. Each code starts one round, however many times the app restarts.</summary>
    public string RunOnStart { get; set; } = string.Empty;

    public long SmallTokenLimit { get; set; } = 800_000;

    public long FullTokenLimit { get; set; } = 3_000_000;

    /// <summary>One round of the training.</summary>
    public long TrainingRoundTokenLimit { get; set; } = 1_000_000;

    /// <summary>All the rounds of the training together, the ones already played included.</summary>
    public long TrainingTokenLimit { get; set; } = 8_000_000;

    public int MaxMinutes { get; set; } = 120;

    public int CaseMinutes { get; set; } = 6;

    /// <summary>The connections of a round, beside those of the application: the pooler of the test database gives few of them in all.</summary>
    public int MaxConnections { get; set; } = 3;

    /// <summary>A round begins by writing in the log which models the provider offers to the key of the platform: the names only, for who chooses which one to compare.</summary>
    public bool ListModels { get; set; }

    /// <summary>The part of the cases that has to be right for the round to pass.</summary>
    public double MinimumRight { get; set; } = 0.9;

    public static (string Code, AgentEvaluationSelection Selection)? ReadStart(string wanted)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        var parts = wanted.Split(':', StringSplitOptions.TrimEntries);
        return parts is [{ Length: > 0 and <= AgentEvaluation.StartCodeMaxLength } code, var cases] && AgentEvaluationSelection.Parse(cases) is { } selection ? (code, selection) : null;
    }

    public long TokenLimitOf(AgentEvaluationSet set) => set == AgentEvaluationSet.Small ? SmallTokenLimit : set.IsTraining() ? TrainingRoundTokenLimit : FullTokenLimit;
}
