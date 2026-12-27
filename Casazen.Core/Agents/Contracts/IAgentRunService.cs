using System.Text.Json;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>What a person sees and does with the runs: the steps themselves belong to <see cref="IAgentRunEngine"/>.</summary>
public interface IAgentRunService
{
    Task<AgentOverview> OverviewAsync(Guid orgId, string userId, CancellationToken ct);

    Task<IReadOnlyList<AgentRunView>> ListAsync(Guid orgId, string userId, AgentRunFilter filter, CancellationToken ct);

    Task<AgentRunView> GetAsync(Guid orgId, string userId, Guid runId, CancellationToken ct);

    Task<AgentRunView> StartAsync(Guid orgId, string userId, Guid flowId, string subjectType, Guid subjectId, CancellationToken ct);

    /// <param name="reason">Why the person said no: CasaZen learns from it. It counts only with a no.</param>
    Task<AgentRunView> AnswerAsync(Guid orgId, string userId, Guid runId, Guid waitId, string option, JsonElement? value, string? reason, CancellationToken ct);

    Task<AgentRunView> TakeOverAsync(Guid orgId, string userId, Guid runId, CancellationToken ct);

    Task<AgentRunView> CancelAsync(Guid orgId, string userId, Guid runId, CancellationToken ct);

    Task<AgentRunView> ResumeAsync(Guid orgId, string userId, Guid runId, CancellationToken ct);
}

public sealed record AgentRunFilter(Guid? FlowId = null, AgentRunStatus? Status = null, Guid? SubjectId = null);

public sealed record AgentOverview(IReadOnlyList<AgentRunView> Questions, int Flows, int RunsToday, int MemoryToConfirm, int Suggestions);

public sealed record AgentRunView(AgentRun Run, string FlowName, AgentSubjectLabel? Subject, AgentWait? OpenWait, AgentRunDetailView? Detail = null)
{
    /// <summary>Who took it over and still has it; <c>null</c> when it is nobody's.</summary>
    public AgentRunAssignee? Assignee { get; init; }

    /// <summary>Whether who is looking may answer <see cref="OpenWait"/>: the answer of anybody else is refused.</summary>
    public bool CanAnswer { get; init; }
}

/// <param name="Name"><c>null</c> when the person has no name to show, or is not in CasaZen any more.</param>
public sealed record AgentRunAssignee(string? Name, bool IsMe);

public sealed record AgentRunDetailView(AgentFlowDefinition Definition, string Goal, IReadOnlyList<AgentStep> Steps, IReadOnlyDictionary<string, bool?> Checks)
{
    /// <summary>What this person can do now, by the same rules <see cref="IAgentRunService.ResumeAsync"/> and <see cref="IAgentRunService.CancelAsync"/> follow.</summary>
    public bool CanResume { get; init; }

    public bool CanCancel { get; init; }
}
