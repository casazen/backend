using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>
/// One request to the provider, with the limits of CasaZen around the library: one time limit for the whole answer, the body the provider accepts, and errors that
/// carry nothing of what was sent or received (<see cref="AgentProviderException"/>).
/// </summary>
internal sealed class AgentProviderClient(AgentProviderConnection connection, string provider, ILogger logger) : DelegatingChatClient(connection.Client)
{
    private static readonly ConcurrentDictionary<string, int> AcceptedVariants = new(StringComparer.OrdinalIgnoreCase);

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var variants = connection.Variants(options ?? new ChatOptions());
        var endpoint = $"{connection.Endpoint}|{variants.Count}";
        var start = Math.Min(AcceptedVariants.GetValueOrDefault(endpoint), variants.Count - 1);
        for (var variant = start; ; variant++)
        {
            try
            {
                var response = await AskAsync(messages, variants[variant], cancellationToken);
                if (variant > start)
                {
                    AcceptedVariants[endpoint] = variant;
                    logger.LogWarning(
                        "The AI provider {Provider} refused optional fields of the request to model {Model}: variant {Variant} is sent from now on",
                        provider, options?.ModelId, variant);
                }

                return response;
            }
            catch (AgentProviderException ex) when (ex.Status is (int)HttpStatusCode.BadRequest or (int)HttpStatusCode.UnprocessableEntity && variant < variants.Count - 1)
            {
                continue;
            }
        }
    }

    private async Task<ChatResponse> AskAsync(IEnumerable<ChatMessage> messages, ChatOptions options, CancellationToken ct)
    {
        // The libraries stop measuring the time when the headers arrive: an answer that never ends would hold the step for ever.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(connection.Timeout);
        try
        {
            return await base.GetResponseAsync(messages, options, limit.Token);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex)
        {
            throw AgentProviderException.From(ex);
        }
    }
}
