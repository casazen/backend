using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>
/// One request to the provider, with the limits of CasaZen around the library: one time limit for the whole answer, the body the provider accepts, and errors that
/// carry nothing of what was sent or received (<see cref="AgentProviderException"/>).
/// </summary>
internal sealed class AgentProviderClient(AgentProviderConnection connection, string provider, ILogger logger) : DelegatingChatClient(connection.Client)
{
    private const int MostShapes = 256;

    private static readonly ConcurrentDictionary<string, int> AcceptedLevels = new(StringComparer.OrdinalIgnoreCase);

    // A service may hold one answer to its shape and refuse another, too deep or too long for it: what is given up for one is still asked for the others.
    private static readonly ConcurrentDictionary<string, int> AcceptedForms = new(StringComparer.OrdinalIgnoreCase);

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var variants = connection.Variants(options ?? new ChatOptions());
        var levels = connection.Levels > 0 && variants.Count % connection.Levels == 0 ? connection.Levels : variants.Count;
        var plain = variants.Count - levels;
        var endpoint = $"{connection.Endpoint}|{levels}";
        // How many forms there are says which list it is: what «schema» gave up for a shape says nothing of «object», asked of the same model.
        var shape = plain == 0 ? endpoint : $"{endpoint}|{plain / levels}|{ShapeOf(options)}";
        var level = Math.Min(AcceptedLevels.GetValueOrDefault(endpoint), levels - 1);
        var form = Math.Min(AcceptedForms.GetValueOrDefault(shape) * levels, plain);

        if (await TryAsync(messages, variants[form + level], isLast: form == plain && level == levels - 1, cancellationToken) is { } first)
            return first;

        if (form < plain)
        {
            if (await TryAsync(messages, variants[plain + level], isLast: level == levels - 1, cancellationToken) is { } formless)
            {
                if (AcceptedForms.Count >= MostShapes)
                    AcceptedForms.Clear();
                AcceptedForms[shape] = (form / levels) + 1;
                logger.LogWarning(
                    "The AI provider {Provider} refused the form number {Form} asked for an answer of model {Model}: the next one is asked from now on for this kind of answer",
                    provider, (form / levels) + 1, options?.ModelId);
                return formless;
            }
        }

        for (var next = level + 1; ; next++)
        {
            if (await TryAsync(messages, variants[plain + next], isLast: next == levels - 1, cancellationToken) is not { } response)
                continue;

            AcceptedLevels[endpoint] = next;
            logger.LogWarning(
                "The AI provider {Provider} refused optional fields of the request to model {Model}: variant {Variant} is sent from now on",
                provider, options?.ModelId, next);
            return response;
        }
    }

    private static string ShapeOf(ChatOptions? options) =>
        (options?.ResponseFormat as ChatResponseFormatJson)?.Schema is { } schema ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(schema.GetRawText())), 0, 8) : string.Empty;

    /// <returns>Nothing when the body was refused and there is a plainer one to send.</returns>
    private async Task<ChatResponse?> TryAsync(IEnumerable<ChatMessage> messages, ChatOptions options, bool isLast, CancellationToken ct)
    {
        try
        {
            return await AskAsync(messages, options, ct);
        }
        catch (AgentProviderException ex) when (ex.Status is (int)HttpStatusCode.BadRequest or (int)HttpStatusCode.UnprocessableEntity && !isLast)
        {
            return null;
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
