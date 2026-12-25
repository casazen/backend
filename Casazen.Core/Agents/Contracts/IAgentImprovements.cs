using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>The better versions ready for a person: what they rest on, what changes, and the yes only they can give.</summary>
public interface IAgentImprovements
{
    /// <summary>What waits for an answer, for the flows the person sees.</summary>
    Task<IReadOnlyList<AgentImprovementView>> ListAsync(Guid orgId, string userId, CancellationToken ct);

    /// <summary>Puts the version in use and starts to observe it.</summary>
    /// <returns>The number of the version now in use.</returns>
    Task<int> AcceptAsync(Guid orgId, string userId, Guid improvementId, CancellationToken ct);

    Task DismissAsync(Guid orgId, string userId, Guid improvementId, CancellationToken ct);
}

/// <param name="Before">The version in use when the trial was made, and <paramref name="After"/> the one proposed: as a person reads them, with no identifiers.</param>
/// <param name="Cases">The cases of the comparison within reach of who looks.</param>
public sealed record AgentImprovementView(
    AgentCandidate Candidate, string FlowName, int NextVersion, bool CanDecide, AgentImprovementResults Results, string? SupplierName, AgentFlowDefinition Before, AgentFlowDefinition After,
    IReadOnlyList<AgentImprovementCaseView> Cases);

public sealed record AgentImprovementCaseView(AgentImprovementCase Case, AgentSubjectLabel? Label);
