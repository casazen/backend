using Casazen.Core.Options;
using Casazen.Infrastructure.External;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>DeepSeek, OpenAI and the compatible services speak the chat completions of the OpenAI library, Anthropic its own messages.</summary>
public sealed class AgentProviderConnector(IHttpClientFactory httpClientFactory, ILogger<AgentProviderConnector> logger) : IAgentProviderConnector
{
    public AgentProviderConnection Connect(AiOptions config)
    {
        var client = httpClientFactory.CreateClient(DeepSeekAiProvider.LongCallHttpClientName);
        return config.UsesAnthropicMessages() ? AnthropicConnection.Open(config, client) : ChatCompletionsConnection.Open(config, client, logger);
    }
}
