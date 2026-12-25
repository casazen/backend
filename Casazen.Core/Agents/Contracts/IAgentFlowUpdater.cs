namespace Casazen.Core.Agents.Contracts;

/// <summary>Brings the flows to the functions of the last release.</summary>
public interface IAgentFlowUpdater
{
    /// <summary>The flows whose version in use is behind the catalog, or that wait for an update, in every organization.</summary>
    Task<IReadOnlyList<AgentFlowReference>> BehindAsync(CancellationToken ct);

    /// <summary>
    /// Prepares the next version of one flow, tries it on the past cases and turns it on only when it is certain; otherwise the flow stays as it is and its owner is told. Asking
    /// again gives nothing more to do until the catalog changes.
    /// </summary>
    Task<AgentFlowUpdateResult> UpdateAsync(Guid orgId, Guid flowId, CancellationToken ct);
}

public sealed record AgentFlowReference(Guid OrgId, Guid FlowId);

public enum AgentFlowUpdateResult
{
    UpToDate,

    /// <summary>The new version is on.</summary>
    Applied,

    /// <summary>The new version is saved and waits for the yes of the person.</summary>
    Offered,

    /// <summary>No version was certain enough: the flow stays as it was, or stops if it cannot work any more.</summary>
    Kept,

    WaitingCredit,

    /// <summary>Somebody else is working on it, or a service did not answer: the next round tries again.</summary>
    Later,

    NotAvailable,
}
