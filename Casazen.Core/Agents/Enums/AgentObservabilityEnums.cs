namespace Casazen.Core.Agents.Enums;

public enum AgentCallKind
{
    Model,
    Tool,
    Script,
    Webhook,
}

public enum AgentAlertKind
{
    ProviderDown,
    Failures,
    Stuck,
    Tokens,
    OutOfLimits,
}

public enum AgentServiceStatus
{
    Ok,
    Degraded,
    Down,
    Off,
}

public enum AgentHealthPeriod
{
    Day,
    Week,
    Month,
}

public enum AgentRunSelection
{
    Failed,
    Stuck,
    WithPerson,
}

public enum AgentEvaluationSet
{
    Small,
    Full,

    /// <summary>The first cases of the training: they try the method and not the Builder.</summary>
    Pilot,

    Train,

    /// <summary>It says whether a remedy stays. Nobody reads its texts to write one.</summary>
    Control,

    /// <summary>It is played at the beginning and at the end, and only its totals are looked at.</summary>
    Exam,
}

public static class AgentEvaluationSets
{
    public static bool IsTraining(this AgentEvaluationSet set) => set is AgentEvaluationSet.Pilot or AgentEvaluationSet.Train or AgentEvaluationSet.Control or AgentEvaluationSet.Exam;
}

/// <summary>What the comparison of two rounds says of the remedy between them.</summary>
public enum AgentRemedyVerdict
{
    Keep,
    Drop,

    /// <summary>Something went wrong once: the cases have to be played three times before saying it.</summary>
    Repeat,
}

public enum AgentEvaluationStatus
{
    Queued,
    Running,
    Passed,
    Failed,
    Stopped,
}
