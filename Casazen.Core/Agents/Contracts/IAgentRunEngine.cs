using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

public interface IAgentRunEngine
{
    /// <summary>Does one step of a run, saves it and plans what comes next. Safe to call at any time and more than once.</summary>
    Task<AgentTickResult> TickAsync(Guid runId, CancellationToken ct);
}

public enum AgentTickResult
{
    NothingToDo,
    Stepped,
    Waiting,
    Closed,
    Busy,
}

/// <summary>Opens and wakes runs. Every method is safe to repeat: the same <c>TriggerKey</c> opens one run.</summary>
public interface IAgentRunStarter
{
    Task<AgentRunStart> StartAsync(AgentRunRequest request, CancellationToken ct);

    Task ScheduleAsync(Guid orgId, Guid runId, CancellationToken ct);
}

public sealed record AgentRunRequest(Guid OrgId, Guid FlowId, AgentSubject Subject, AgentTriggerKind Trigger, string TriggerKey);

public sealed record AgentRunStart(AgentRunStartOutcome Outcome, AgentRun? Run);

public enum AgentRunStartOutcome
{
    Started,
    AlreadyStarted,
    AlreadyActive,
    NotAvailable,
}

/// <summary>Moves the flows of a person who can no longer run them to an administrator, or to the owner of the organization.</summary>
public interface IAgentFlowOwnership
{
    /// <summary>Stages the change on the context of the caller, which saves it with its own.</summary>
    Task<int> HandOverFlowsAsync(Guid orgId, string userId, CancellationToken ct);

    /// <summary>
    /// Null when there is nobody to give it to. The flow of who left then stops; the flow of who is still in the team stays theirs and works where they still can.
    /// </summary>
    Task<string?> HandOverFlowAsync(AgentFlow flow, AgentOwnerLoss why, CancellationToken ct);

    /// <summary>The administrator a flow of this person would pass to.</summary>
    Task<string?> AdministratorAsync(Guid orgId, string exceptUserId, CancellationToken ct);
}

/// <summary>Tells the open sessions that something moved. It never throws and never carries personal data.</summary>
public interface IAgentRealtimePublisher
{
    Task RunChangedAsync(Guid orgId, Guid runId, Guid flowId, Guid? propertyId, AgentRunStatus status, CancellationToken ct);

    Task QuestionAsync(Guid orgId, Guid runId, Guid? propertyId, AgentQuestion question, CancellationToken ct);
}
