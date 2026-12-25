using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// The flows of an organization. Every method checks what the person may do: who made a flow and the administrators change it, who reaches its houses sees it.
/// </summary>
public interface IAgentFlowService
{
    Task<IReadOnlyList<AgentFlowView>> ListAsync(Guid orgId, string userId, AgentFlowFilter filter, CancellationToken ct);

    Task<AgentFlowView> GetAsync(Guid orgId, string userId, Guid flowId, CancellationToken ct);

    Task<AgentFlowView> CreateAsync(Guid orgId, string userId, AgentFlowDraft draft, CancellationToken ct);

    Task<AgentFlowView> UpdateAsync(Guid orgId, string userId, Guid flowId, AgentFlowChange change, CancellationToken ct);

    Task DeleteAsync(Guid orgId, string userId, Guid flowId, CancellationToken ct);

    /// <exception cref="Casazen.Core.Exceptions.DomainConflictException"><c>flow_version_conflict</c>: somebody changed the flow in the meantime.</exception>
    Task<AgentFlowView> AddVersionAsync(Guid orgId, string userId, Guid flowId, AgentVersionDraft draft, CancellationToken ct);

    Task<AgentFlowView> ActivateAsync(Guid orgId, string userId, Guid flowId, CancellationToken ct);

    Task<AgentFlowView> PauseAsync(Guid orgId, string userId, Guid flowId, CancellationToken ct);

    Task<AgentFlowView> RestoreAsync(Guid orgId, string userId, Guid flowId, int version, CancellationToken ct);

    Task<AgentFlowView> DuplicateAsync(Guid orgId, string userId, Guid flowId, string? name, CancellationToken ct);
}

public sealed record AgentFlowFilter(AgentFlowStatus? Status = null, AgentStepKind? Kind = null, string? Text = null);

public sealed record AgentScriptDraft(string StepKey, string Code, string Explanation, IReadOnlyList<string> AllowedFunctions);

/// <summary>
/// <paramref name="Scripts"/> holds the code of the <c>script</c> steps: only the Builder and CasaZen write it, so the API of the flows never takes it from a user.
/// </summary>
public sealed record AgentFlowDraft(
    string Name,
    AgentFlowDefinition Definition,
    AgentAutonomy? Autonomy = null,
    IReadOnlyList<Guid>? PropertyIds = null,
    string? Reason = null,
    AgentVersionAuthor Author = AgentVersionAuthor.Person,
    IReadOnlyList<AgentScriptDraft>? Scripts = null);

public sealed record AgentVersionDraft(
    AgentFlowDefinition Definition,
    string Reason,
    int BaseVersion,
    AgentVersionAuthor Author = AgentVersionAuthor.Person,
    IReadOnlyList<AgentScriptDraft>? Scripts = null);

/// <summary>A member left <c>null</c> stays as it is; the two flags tell «no limit» and «every house» from «not said».</summary>
public sealed record AgentFlowChange(
    string? Name = null,
    AgentAutonomy? Autonomy = null,
    decimal? MaxAmount = null,
    bool ClearMaxAmount = false,
    IReadOnlyList<Guid>? PropertyIds = null,
    bool AllProperties = false,
    string? OwnerId = null);

/// <param name="People">The names of the people of the flow, by their identifier: <c>null</c> for who has none to show, nothing for who is not in CasaZen any more.</param>
public sealed record AgentFlowView(
    AgentFlow Flow,
    AgentFlowVersion Version,
    AgentFlowDefinition Definition,
    bool CanEdit,
    AgentFlowStats Stats,
    IReadOnlyDictionary<string, string?> People,
    AgentFlowDetailView? Detail = null);

public sealed record AgentFlowStats(int Done30Days, int Total30Days, int AskedYou30Days, int Running)
{
    /// <summary>The AI tokens of a finished case of the last 30 days, on average. <c>null</c> without a case.</summary>
    public int? TokensPerCase { get; init; }

    public long TokensThisMonth { get; init; }
}

public sealed record AgentFlowDetailView(
    IReadOnlyList<AgentFlowVersion> Versions,
    IReadOnlyList<AgentScript> Scripts,
    IReadOnlyDictionary<string, AgentWebhookTarget> WebhookTargets,
    IReadOnlyDictionary<string, AgentRunStatus> StepStatuses,
    IReadOnlyDictionary<string, AgentToolEffect> ToolEffects,
    Casazen.Core.Entities.Routine? Routine,
    AgentFlowNotice? Notice)
{
    /// <summary>The numbers of the versions that use functions no longer there: they cannot come back.</summary>
    public IReadOnlySet<int> Outdated { get; init; } = new HashSet<int>();
}
