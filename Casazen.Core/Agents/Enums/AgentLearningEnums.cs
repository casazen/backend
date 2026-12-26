namespace Casazen.Core.Agents.Enums;

public enum AgentMemoryScope
{
    Organization,
    Property,
    Supplier,
    Person,
    GuestRequests,
    Solutions,
    Flow,
}

public enum AgentMemorySource
{
    Operator,
    Observed,
    System,
}

public enum AgentMemoryTrust
{
    Explicit,
    Confirmed,
    Inferred,
}

public enum AgentMemoryStatus
{
    Proposed,
    Active,
    Rejected,
    Expired,
}

public enum AgentBuilderSignalKind
{
    Answer,

    /// <summary>The person cancelled the draft, or never came back to it.</summary>
    Refused,

    /// <summary>The flow was deleted after it had been switched on.</summary>
    Stopped,
}

public enum AgentErrorKind
{
    MissingData,
    Tool,
    Decision,
    Rule,
    ExternalEvent,
}

public enum AgentLessonStatus
{
    Open,
    Grouped,
    Applied,
    Dismissed,
}

public enum AgentCandidateStatus
{
    Draft,
    Testing,
    Proposed,
    Applied,
    Rejected,
    Stale,
    RolledBack,
}

public enum AgentTestCaseOrigin
{
    History,
    Lesson,
    Sample,
    Safety,
}

public enum AutomationSuggestionStatus
{
    Proposed,
    Snoozed,
    Dismissed,
    Accepted,
}

public enum AgentRequestStatus
{
    Asking,
    Proposal,
    Match,
    Conflict,
    NotPossible,
    Testing,
    Ready,
    Done,
}
