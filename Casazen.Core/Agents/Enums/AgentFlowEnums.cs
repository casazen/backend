namespace Casazen.Core.Agents.Enums;

public enum AgentFlowStatus
{
    Draft,
    Testing,
    Active,
    Paused,
    NeedsAttention,
}

public enum AgentAutonomy
{
    Ask,
    WithinLimits,
    TestOnly,
}

public enum AgentStepKind
{
    Routine,
    Script,
    Webhook,
    Agent,
    Check,
    Confirm,
    Builtin,
    Browser,
}

public enum AgentTriggerKind
{
    Event,
    Schedule,
    Request,
    Webhook,
}

public enum AgentVersionAuthor
{
    Person,
    Builder,
    System,
}

public enum AgentWebhookTargetStatus
{
    Pending,
    Confirmed,
    Revoked,
}

public enum AgentFlowNoticeStatus
{
    Applied,
    WaitingCredit,

    // A new version is ready and needs the yes of the person: it may do more, or ask them less.
    Available,

    // Nothing was certain enough: the flow goes on as it was.
    Kept,

    // The flow cannot work any more as it is, and nobody could adapt it: it waits for a person.
    Stopped,
}
