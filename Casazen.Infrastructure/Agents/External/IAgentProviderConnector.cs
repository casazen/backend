using Casazen.Core.Options;

namespace Casazen.Infrastructure.Agents.External;

public interface IAgentProviderConnector
{
    AgentProviderConnection Connect(AiOptions config);
}
