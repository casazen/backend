using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// One version of a function of CasaZen, with the words of the user: what it is, what it does and what is possible since this version («Adesso puoi…»). A flow keeps the version it was
/// written with (<c>AgentFlowDependency</c>): a newer one here is what makes it worth adapting.
/// </summary>
public sealed record AgentToolRelease(
    string Name,
    int Version,
    string Fingerprint,
    AgentToolEffect Effect,
    AgentConfirmation Confirmation,
    string? FeatureFlag,
    AgentFlowText Title,
    AgentFlowText Detail,
    AgentFlowText News);

public interface IAgentToolReleases
{
    /// <summary>Every version still reachable, by name and version.</summary>
    IReadOnlyList<AgentToolRelease> All { get; }

    AgentToolRelease? Latest(string name);

    /// <summary>What changed after the version a flow uses, the oldest first.</summary>
    IReadOnlyList<AgentToolRelease> After(string name, int version);
}
