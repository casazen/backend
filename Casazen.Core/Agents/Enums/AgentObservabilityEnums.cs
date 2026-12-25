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
}

public enum AgentEvaluationStatus
{
    Queued,
    Running,
    Passed,
    Failed,
    Stopped,
}
