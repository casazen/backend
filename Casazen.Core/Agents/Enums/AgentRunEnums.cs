namespace Casazen.Core.Agents.Enums;

public enum AgentRunStatus
{
    Running,
    Waiting,
    WaitingPerson,
    Done,
    Failed,
    HandedOver,
    Cancelled,
}

public enum AgentWaitKind
{
    Event,
    Time,
    Confirmation,
    Reply,
    PersonalAccess,
}
