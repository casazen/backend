using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Options;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.External.Meta;

// Unknown: a timeout, a network error, an answer that is not JSON, a 5xx without a Graph error. After a call that publishes, nothing can be
// told about it: the caller checks what was posted before trying again.
public enum MetaCallKind
{
    Ok,
    GraphError,
    Unknown,
}

// The message of a Graph error is never read or kept: it can quote the post or the person.
public sealed record MetaGraphError(int Code, int? Subcode, string? Type, string? TraceId);

public sealed record MetaGraphResponse(MetaCallKind Kind, JsonElement Body, MetaGraphError? Error, TimeSpan? RegainAccessIn)
{
    public bool Ok => Kind == MetaCallKind.Ok;

    public string? Text(string name) =>
        Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? value.ToString() : null;
}

// Every call that carries an access token carries its appsecret_proof too: the Meta app has «Require App Secret» on. The two OAuth exchanges
// carry no access token: they authenticate with the client secret itself. Logs name only the path template, the Graph code and the trace id,
// never a URL (it holds the proof, the code or the secret) or a token; the HTTP client logs are removed at registration.
public sealed class MetaGraphClient(HttpClient http, IOptions<MetaSocialOptions> options, ILogger<MetaGraphClient> logger)
{
    public const string HttpClientName = "MetaGraph";
    public static readonly Uri BaseAddress = new("https://graph.facebook.com/");

    private MetaSocialOptions Settings => options.Value;

    public string AppToken => $"{Settings.AppId.Trim()}|{Settings.AppSecret.Trim()}";

    public static string Proof(string appSecret, string token) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret.Trim()), Encoding.UTF8.GetBytes(token)));

    public Task<MetaGraphResponse> GetAsync(string template, string path, IReadOnlyDictionary<string, string?> query, string token,
        CancellationToken ct) => SendAsync(HttpMethod.Get, template, path, query, form: null, token, ct);

    public Task<MetaGraphResponse> PostAsync(string template, string path, IReadOnlyDictionary<string, string?> form, string token,
        CancellationToken ct) => SendAsync(HttpMethod.Post, template, path, new Dictionary<string, string?>(), form, token, ct);

    public Task<MetaGraphResponse> DeleteAsync(string template, string path, string token, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, template, path, new Dictionary<string, string?>(), form: null, token, ct);

    public Task<MetaGraphResponse> ExchangeCodeAsync(string code, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, "oauth/access_token(code)", "oauth/access_token", new Dictionary<string, string?>
        {
            ["client_id"] = Settings.AppId.Trim(),
            ["redirect_uri"] = Settings.RedirectUri,
            ["client_secret"] = Settings.AppSecret.Trim(),
            ["code"] = code,
        }, form: null, token: null, ct);

    public Task<MetaGraphResponse> LongLivedAsync(string userToken, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, "oauth/access_token(fb_exchange_token)", "oauth/access_token", new Dictionary<string, string?>
        {
            ["grant_type"] = "fb_exchange_token",
            ["client_id"] = Settings.AppId.Trim(),
            ["client_secret"] = Settings.AppSecret.Trim(),
            ["fb_exchange_token"] = userToken,
        }, form: null, token: null, ct);

    public Task<MetaGraphResponse> DebugTokenAsync(string inputToken, CancellationToken ct) =>
        GetAsync("debug_token", "debug_token", new Dictionary<string, string?> { ["input_token"] = inputToken }, AppToken, ct);

    private async Task<MetaGraphResponse> SendAsync(HttpMethod method, string template, string path, IReadOnlyDictionary<string, string?> query,
        IReadOnlyDictionary<string, string?>? form, string? token, CancellationToken ct)
    {
        var parameters = query.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value);
        if (token is not null) parameters["appsecret_proof"] = Proof(Settings.AppSecret, token);
        var url = QueryHelpers.AddQueryString($"{Settings.ApiVersion}/{path}", parameters);
        using var request = new HttpRequestMessage(method, new Uri(BaseAddress, url));
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (form is not null)
            request.Content = new FormUrlEncodedContent(form.Where(p => p.Value is not null).Select(p => new KeyValuePair<string, string>(p.Key, p.Value!)));

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Meta Graph {Method} {Template}: no answer ({Error})", method.Method, template, e.GetType().Name);
            return new MetaGraphResponse(MetaCallKind.Unknown, default, null, null);
        }

        using (response)
        {
            var regain = RegainAccessIn(response.Headers);
            JsonElement body;
            try
            {
                var text = await response.Content.ReadAsStringAsync(ct);
                using var document = JsonDocument.Parse(text);
                body = document.RootElement.Clone();
            }
            catch (Exception e) when (e is JsonException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning("Meta Graph {Method} {Template}: {Status} without JSON", method.Method, template, (int)response.StatusCode);
                return new MetaGraphResponse(MetaCallKind.Unknown, default, null, regain);
            }

            if (ErrorOf(body) is { } error)
            {
                logger.LogWarning("Meta Graph {Method} {Template}: {Status}, code {Code}/{Subcode}, trace {Trace}", method.Method, template,
                    (int)response.StatusCode, error.Code, error.Subcode, error.TraceId);
                return new MetaGraphResponse(MetaCallKind.GraphError, body, error, regain);
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Meta Graph {Method} {Template}: {Status} without a Graph error", method.Method, template, (int)response.StatusCode);
                return new MetaGraphResponse(MetaCallKind.Unknown, body, null, regain);
            }

            return new MetaGraphResponse(MetaCallKind.Ok, body, null, regain);
        }
    }

    private static MetaGraphError? ErrorOf(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
            return null;
        return new MetaGraphError(
            Number(error, "code") ?? 0,
            Number(error, "error_subcode"),
            error.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null,
            error.TryGetProperty("fbtrace_id", out var trace) && trace.ValueKind == JsonValueKind.String ? trace.GetString() : null);
    }

    private static int? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number
        : element.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out number) ? number
        : null;

    // X-Business-Use-Case-Usage: {"<id>":[{"estimated_time_to_regain_access":<minutes>,…}]}; the largest wait wins.
    private static TimeSpan? RegainAccessIn(HttpResponseHeaders headers)
    {
        var minutes = 0;
        foreach (var name in new[] { "X-Business-Use-Case-Usage", "X-App-Usage" })
        {
            if (!headers.TryGetValues(name, out var values)) continue;
            foreach (var value in values)
            {
                try
                {
                    using var document = JsonDocument.Parse(value);
                    minutes = Math.Max(minutes, LargestWait(document.RootElement));
                }
                catch (JsonException)
                {
                }
            }
        }

        return minutes > 0 ? TimeSpan.FromMinutes(minutes) : null;
    }

    private static int LargestWait(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Select(p =>
            p.NameEquals("estimated_time_to_regain_access") && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var m)
                ? m : LargestWait(p.Value)).DefaultIfEmpty(0).Max(),
        JsonValueKind.Array => element.EnumerateArray().Select(LargestWait).DefaultIfEmpty(0).Max(),
        _ => 0,
    };
}
