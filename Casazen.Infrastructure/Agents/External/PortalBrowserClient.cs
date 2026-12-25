using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>Talks to the service of the isolated browser. The addresses hold the names of the sessions and the bodies hold passwords: neither goes to a log.</summary>
public sealed class PortalBrowserClient(HttpClient http, IOptionsMonitor<PortalOptions> options, ILogger<PortalBrowserClient> logger) : IPortalBrowser
{
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(20);

    public bool IsConfigured => Address() is not null && options.CurrentValue.Browser.Key is { Length: >= PortalBrowserProtocol.MinKeyLength };

    public async Task<PortalBrowserOpening> OpenAsync(PortalBrowserSession session, CancellationToken ct)
    {
        if (!IsConfigured)
            return new PortalBrowserOpening(null, PortalBrowserErrors.BrowserFailed);

        using var response = await SendAsync(HttpMethod.Post, PortalBrowserProtocol.SessionsPath, session, ct);
        if (response is { IsSuccessStatusCode: true })
            return new PortalBrowserOpening((await response.Content.ReadFromJsonAsync<PortalBrowserSessionId>(ct))?.Id, null);

        LogRefusal(response, "open");
        return new PortalBrowserOpening(null, response?.StatusCode == HttpStatusCode.TooManyRequests ? PortalBrowserErrors.Busy : PortalBrowserErrors.BrowserFailed);
    }

    public async Task<PortalBrowserReply> ActAsync(string session, PortalBrowserAction action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        using var response = await SendAsync(HttpMethod.Post, $"{PortalBrowserProtocol.SessionsPath}/{session}/actions", action, ct);
        if (response?.StatusCode == HttpStatusCode.NotFound)
            return new PortalBrowserReply(false, PortalBrowserErrors.SessionGone);
        if (response is { IsSuccessStatusCode: true } && await response.Content.ReadFromJsonAsync<PortalBrowserReply>(ct) is { } reply)
            return reply;

        LogRefusal(response, action.Kind);
        return new PortalBrowserReply(false, PortalBrowserErrors.BrowserFailed);
    }

    // Also when the work was cancelled: a browser left open is an access left open.
    public async Task CloseAsync(string session)
    {
        using var limit = new CancellationTokenSource(CloseTimeout);
        using var response = await SendAsync(HttpMethod.Delete, $"{PortalBrowserProtocol.SessionsPath}/{session}", null, limit.Token);
        if (response is not { IsSuccessStatusCode: true })
            LogRefusal(response, "close");
    }

    private async Task<HttpResponseMessage?> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        if (Address() is not { } address)
            return null;

        using var request = new HttpRequestMessage(method, new Uri(address, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.CurrentValue.Browser.Key);
        if (body is not null)
            request.Content = JsonContent.Create(body, body.GetType(), options: JsonSerializerOptions.Web);
        try
        {
            return await http.SendAsync(request, ct);
        }
        catch (Exception error) when (error is HttpRequestException || (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    // Outside the private network of the deployment the passwords would travel in clear.
    private Uri? Address() =>
        Uri.TryCreate(options.CurrentValue.Browser.Url, UriKind.Absolute, out var address)
        && (address.Scheme == Uri.UriSchemeHttps
            || (address.Scheme == Uri.UriSchemeHttp && (address.IsLoopback || address.Host.EndsWith(".railway.internal", StringComparison.OrdinalIgnoreCase))))
            ? address
            : null;

    private void LogRefusal(HttpResponseMessage? response, string action) =>
        logger.LogWarning("The browser service did not do {Action}: {Status}", action, response is null ? "no answer" : ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture));
}
