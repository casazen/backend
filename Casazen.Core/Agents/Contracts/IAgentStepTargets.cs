using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// What a step of one kind can be pointed at in an organization: the confirmed addresses of a webhook, the operations of a connected site, the jobs CasaZen does by itself. The
/// Builder offers a kind of step with a target only if somebody registers its targets, and never one that is not in this list.
/// </summary>
public interface IAgentStepTargets
{
    AgentStepKind Kind { get; }

    Task<IReadOnlyList<AgentStepTarget>> ListAsync(Guid orgId, string userId, CancellationToken ct);
}

/// <param name="Target">What goes in the <c>target</c> of the step.</param>
/// <param name="Meaning">What it does, for the AI: never a secret, an address or a name of a person.</param>
public sealed record AgentStepTarget(string Target, string Meaning);
