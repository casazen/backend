using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>
/// Sends a signed message to an address an administrator confirmed. It connects through <see cref="SafeExternalHttpClient.CreateHandler"/>: https only, no proxy, and a connection to the
/// very address that was resolved and found public, so neither a private address nor a DNS answer that changes gets it inside.
/// </summary>
public sealed class AgentWebhookSender : IAgentWebhookSender, IDisposable
{
    private const string UserAgent = "CasaZen-Webhook/1.0";
    private const string JsonType = "application/json";

    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly SafeExternalHttpOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<AgentWebhookSender> _logger;

    public AgentWebhookSender(IOptions<SafeExternalHttpOptions> options, IExternalHostResolver resolver, TimeProvider clock, ILogger<AgentWebhookSender> logger)
        : this(options.Value, SafeExternalHttpClient.CreateHandler(options.Value, resolver), clock, logger)
    {
    }

    internal AgentWebhookSender(SafeExternalHttpOptions options, HttpMessageHandler handler, TimeProvider clock, ILogger<AgentWebhookSender> logger)
    {
        _options = options;
        _clock = clock;
        _logger = logger;
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
    }

    public async Task<AgentWebhookAnswer> SendAsync(AgentWebhookMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!ExternalUrlPolicy.TryParse(message.Url, _options.EffectiveAllowedPorts, out var first))
            return new AgentWebhookAnswer(AgentWebhookOutcome.Blocked);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.EffectiveTimeout < Longest ? _options.EffectiveTimeout : Longest);
        try
        {
            var url = first;
            for (var redirects = 0; ; redirects++)
            {
                using var request = RequestOf(url, message);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                var status = (int)response.StatusCode;
                if (status is < 300 or >= 400)
                    return new AgentWebhookAnswer(OutcomeOf(response.StatusCode), status);

                if (NextOf(first, url, response) is not { } next || redirects >= _options.EffectiveMaxRedirects)
                {
                    _logger.LogWarning("The agent webhook {MessageId} was sent elsewhere by {Host} ({Status}): not followed", message.Id, first.IdnHost, status);
                    return new AgentWebhookAnswer(AgentWebhookOutcome.Redirected, status);
                }

                url = next;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("The agent webhook {MessageId} got no answer in time from {Host}", message.Id, first.IdnHost);
            return new AgentWebhookAnswer(AgentWebhookOutcome.Unreachable);
        }
        catch (HttpRequestException ex)
        {
            var refused = Causes(ex).OfType<ExternalFetchException>().Any(cause => cause.Failure is ExternalFetchFailure.BlockedDestination or ExternalFetchFailure.InvalidUrl);
            _logger.LogWarning("The agent webhook {MessageId} did not reach {Host}: {Error}", message.Id, first.IdnHost, refused ? "internal address" : ex.HttpRequestError);
            return new AgentWebhookAnswer(refused ? AgentWebhookOutcome.Blocked : AgentWebhookOutcome.Unreachable);
        }
    }

    public void Dispose() => _http.Dispose();

    private HttpRequestMessage RequestOf(Uri url, AgentWebhookMessage message)
    {
        var timestamp = _clock.GetUtcNow().ToUnixTimeSeconds();
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = new ReadOnlyMemoryContent(message.Body),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(JsonType, "utf-8");
        request.Headers.Add(WebhookSignature.IdHeader, message.Id);
        request.Headers.Add(WebhookSignature.TimestampHeader, timestamp.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add(WebhookSignature.SignatureHeader, WebhookSignature.Sign(message.Secret, message.Id, timestamp, message.Body.Span));
        return request;
    }

    private static AgentWebhookOutcome OutcomeOf(HttpStatusCode status) => status switch
    {
        >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices => AgentWebhookOutcome.Delivered,
        HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or (HttpStatusCode)425 or >= HttpStatusCode.InternalServerError => AgentWebhookOutcome.Unreachable,
        _ => AgentWebhookOutcome.Refused,
    };

    // Only the two answers that keep the message as it is, and only inside the host that was confirmed: another one is another recipient.
    private Uri? NextOf(Uri confirmed, Uri current, HttpResponseMessage response)
    {
        if (response.StatusCode is not (HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) || response.Headers.Location is not { } location)
            return null;

        var target = location.IsAbsoluteUri && !location.IsFile ? location : new Uri(current, location.OriginalString);
        return ExternalUrlPolicy.TryValidate(target, _options.EffectiveAllowedPorts, out var next)
               && string.Equals(next.IdnHost, confirmed.IdnHost, StringComparison.OrdinalIgnoreCase) && next.Port == confirmed.Port
            ? next
            : null;
    }

    private static IEnumerable<Exception> Causes(Exception exception)
    {
        for (var cause = exception.InnerException; cause is not null; cause = cause.InnerException)
            yield return cause;
    }
}
