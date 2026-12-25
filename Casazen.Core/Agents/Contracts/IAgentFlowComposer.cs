using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// Writes the definition of a flow from what a person, or CasaZen after a release, wants of it. What comes back is already checked: the names are of the catalog, the person may use
/// every tool, the scripts passed the analysis, the payments ask. Nothing is saved.
/// </summary>
public interface IAgentFlowComposer
{
    Task<AgentFlowComposition> ComposeAsync(AgentFlowWish wish, CancellationToken ct);
}

/// <param name="UserId">Whose permissions the flow may use: the composition never goes beyond them.</param>
/// <param name="Instruction">What the flow has to do, or what has to change in it.</param>
/// <param name="FlowId">The flow to change. Without it a new one is written.</param>
/// <param name="Purpose">Who pays: one of <see cref="AgentTokenPurposes"/>.</param>
public sealed record AgentFlowWish(Guid OrgId, string UserId, string Instruction, Guid? FlowId = null, string Purpose = AgentTokenPurposes.Agents);

public sealed record AgentFlowComposition(AgentFlowCompositionOutcome Outcome)
{
    public AgentRequestProposal? Proposal { get; init; }

    /// <summary>What changes, before and after, when the wish is about a flow that is there.</summary>
    public AgentRequestMatch? Change { get; init; }

    /// <summary>The flow that would do the same job on the same cases: one of the two has to stop.</summary>
    public AgentRequestMatch? Conflict { get; init; }

    public AgentRequestGap? Gap { get; init; }

    /// <summary>What is not clear: whoever asked has to say it and ask again.</summary>
    public string? Question { get; init; }

    /// <summary>The code of the reason when there is no proposal, or the problems the definition still has.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    /// <summary>The codes of what was refused before the flow was right.</summary>
    public IReadOnlyList<string> Refused { get; init; } = [];

    public int Tokens { get; init; }
}

public enum AgentFlowCompositionOutcome
{
    Written,

    /// <summary>The flow already does it.</summary>
    AlreadyDone,
    NeedsAnswer,
    NotPossible,

    /// <summary>The model gave twice a flow that cannot be accepted.</summary>
    Invalid,
    OutOfCredit,
    Unavailable,
}
