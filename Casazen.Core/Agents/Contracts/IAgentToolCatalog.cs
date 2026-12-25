namespace Casazen.Core.Agents.Contracts;

public interface IAgentToolCatalog
{
    IReadOnlyList<AgentToolDescriptor> All { get; }

    IAgentTool? Find(string name, int? version = null);
}
