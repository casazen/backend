namespace Casazen.Core.Agents.Options;

public sealed class AgentEngineOptions
{
    public const string SectionName = "Agents";

    /// <summary>How long a run with no deadline of its own may last before it goes to a person.</summary>
    public int DefaultDeadlineHours { get; set; } = 24 * 7;

    /// <summary>From how many hours before the deadline it counts as at risk.</summary>
    public int DeadlineRiskHours { get; set; } = 3;

    /// <summary>How often a run that waits for its result looks again, besides at every event about its case.</summary>
    public int GoalRecheckMinutes { get; set; } = 60;

    /// <summary>How long a question waits for an answer when neither the step nor the deadline says it.</summary>
    public int QuestionHours { get; set; } = 48;

    public int MaxOutputTokensPerDecision { get; set; } = 1_500;

    /// <summary>A schedule missed by more than this is not caught up: a morning job at night is worse than none.</summary>
    public int ScheduleCatchUpHours { get; set; } = 6;

    public int TrialCases { get; set; } = 10;
}
