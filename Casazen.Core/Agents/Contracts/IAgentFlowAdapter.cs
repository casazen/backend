namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// Rewrites the code of a flow somebody customised, when a function it calls has changed and no <see cref="IAgentFlowTransformation"/> covers it. It touches the code only: steps, limits,
/// confirmations and recipients are not among the things it can answer with.
/// </summary>
public interface IAgentFlowAdapter
{
    Task<AgentFlowAdaptation> AdaptAsync(AgentFlowAdaptationRequest request, CancellationToken ct);
}

/// <param name="Scripts">The scripts that call a changed function.</param>
public sealed record AgentFlowAdaptationRequest(Guid OrgId, IReadOnlyList<AgentScriptDraft> Scripts, IReadOnlyList<AgentFunctionChange> Changes);

/// <param name="Scripts">The scripts of the request with their new code; empty unless <see cref="AgentFlowAdaptationOutcome.Adapted"/>.</param>
public sealed record AgentFlowAdaptation(AgentFlowAdaptationOutcome Outcome, IReadOnlyList<AgentScriptDraft> Scripts);

public enum AgentFlowAdaptationOutcome
{
    Adapted,

    /// <summary>There is no safe way to do it: the flow stays as it is.</summary>
    NotPossible,

    OutOfCredit,

    /// <summary>The service did not answer: worth another try later.</summary>
    Unavailable,
}
