namespace Casazen.Core.Agents.Contracts;

/// <summary>What an agent knows how to do: the instructions of the product for one kind of work. Written by CasaZen, never by a user or by the AI.</summary>
public sealed record AgentSkill(string Name, string Instructions);

public interface IAgentSkillCatalog
{
    IReadOnlyCollection<string> Names { get; }

    AgentSkill? Find(string name);
}
