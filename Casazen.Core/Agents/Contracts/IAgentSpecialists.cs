using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>A specialist as the user meets it: what it is for, what it uses and what it never does by itself.</summary>
public sealed record AgentSpecialistCard(
    string Key,
    AgentFlowText Name,
    AgentFlowText Mission,
    AgentFlowText NeverAlone,
    bool UsesAi,
    IReadOnlyList<string> Skills,
    IReadOnlyList<string> Tools);

public interface IAgentSpecialists
{
    IReadOnlyList<AgentSpecialistCard> All { get; }

    AgentSpecialistCard? Find(string key);
}
