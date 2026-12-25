using System.Collections.Concurrent;
using Casazen.Infrastructure.Agents.Services.Observability;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>
/// The door to Microsoft Agent Framework: one question, one answer. The framework keeps nothing between two calls and runs no tool, because the engine saves the
/// decision, asks for the confirmations and runs the tool itself.
/// </summary>
internal static class AgentRunner
{
    public const string TracingSource = AgentTelemetry.FrameworkSourceName;

    private const string AgentName = "casazen";

    // One agent for each provider and not for each call: every agent opens a source of spans and a set of metrics, which a collector would see as new ones every time.
    private static readonly ConcurrentDictionary<string, AIAgent> Agents = new(StringComparer.OrdinalIgnoreCase);

    public static Task<AgentResponse> AskAsync(string provider, IChatClient client, IReadOnlyList<ChatMessage> messages, ChatOptions options, CancellationToken ct) =>
        Agents.GetOrAdd(provider, Create).RunAsync(messages, session: null, new ChatClientAgentRunOptions(options) { ChatClientFactory = _ => client }, ct);

    private static AIAgent Create(string provider)
    {
        // Without «as is» the framework adds the client that runs the tools and asks again.
        var agent = new ChatClientAgent(new ProviderName(provider), new ChatClientAgentOptions { Id = AgentName, Name = AgentName, UseProvidedChatClientAsIs = true });
        // Explicit, because an environment variable can turn the texts on.
        return new OpenTelemetryAgent(agent, TracingSource) { EnableSensitiveData = false };
    }

    /// <summary>The client of an agent is chosen at every call. This one only names the provider in the tracing, without its address.</summary>
    private sealed class ProviderName(string provider) : IChatClient
    {
        private readonly ChatClientMetadata _metadata = new(provider.ToLowerInvariant());

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Every call names its client.");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Every call names its client.");

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType == typeof(ChatClientMetadata) ? _metadata : null;

        public void Dispose()
        {
        }
    }
}
