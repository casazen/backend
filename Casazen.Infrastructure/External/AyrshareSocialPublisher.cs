using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.External;

// One Ayrshare profile per organization (Business plan), linked by the host on Ayrshare's page, so CasaZen never handles the networks'
// credentials. Provider errors are reduced to short codes: their messages can quote the post.
public sealed class AyrshareSocialPublisher(HttpClient http, IOptions<SocialPublishingOptions> options, ILogger<AyrshareSocialPublisher> logger)
    : ISocialPublisher, IHostedSocialLink
{
    public const string HttpClientName = "Ayrshare";

    private static readonly string[] Networks = ["instagram", "facebook", "linkedin"];

    public string Name => SocialOptions.Ayrshare;

    public bool IsConfigured => options.Value.IsConfigured;

    public IReadOnlyList<string> Platforms => Networks;

    private HttpRequestMessage Request(HttpMethod method, string path, string? profileKey, object? body = null)
    {
        var settings = options.Value;
        if (!settings.IsConfigured) throw new DomainRuleException("marketing_social_unavailable", "marketing_social_unavailable");
        var request = new HttpRequestMessage(method, new Uri(new Uri(settings.BaseUrl), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        if (profileKey is not null) request.Headers.Add("Profile-Key", profileKey);
        if (body is not null) request.Content = JsonContent.Create(body);
        return request;
    }

    private async Task<JsonDocument> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using (request)
        {
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, ct);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning(e, "Ayrshare unreachable ({Path})", request.RequestUri?.AbsolutePath);
                throw new DomainRuleException("marketing_social_provider_error", "marketing_social_provider_error");
            }

            using (response)
            {
                JsonDocument document;
                try
                {
                    document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                }
                catch (JsonException)
                {
                    logger.LogWarning("Ayrshare answered {Status} without JSON ({Path})", (int)response.StatusCode, request.RequestUri?.AbsolutePath);
                    throw new DomainRuleException("marketing_social_provider_error", "marketing_social_provider_error");
                }

                if (response.IsSuccessStatusCode || request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/api/post", StringComparison.Ordinal))
                    return document;

                logger.LogWarning("Ayrshare answered {Status} on {Path} (code {Code})", (int)response.StatusCode, request.RequestUri?.AbsolutePath,
                    Code(document.RootElement));
                document.Dispose();
                throw new DomainRuleException("marketing_social_provider_error", "marketing_social_provider_error");
            }
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static string? Code(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty("code", out var code) ? code.ToString() : null;

    public async Task<SocialProfile> CreateProfileAsync(string title, CancellationToken cancellationToken = default)
    {
        using var document = await SendAsync(Request(HttpMethod.Post, "api/profiles", null, new { title }), cancellationToken);
        var key = Text(document.RootElement, "profileKey");
        if (string.IsNullOrWhiteSpace(key)) throw new DomainRuleException("marketing_social_provider_error", "marketing_social_provider_error");
        return new SocialProfile(key, Text(document.RootElement, "refId"));
    }

    public async Task<Uri> LinkUrlAsync(string profileKey, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var body = new Dictionary<string, object?>
        {
            ["profileKey"] = profileKey,
            ["allowedSocial"] = new[] { "instagram", "facebook", "linkedin" },
            ["language"] = "it",
        };
        if (!string.IsNullOrWhiteSpace(settings.LinkDomain)) body["domain"] = settings.LinkDomain;
        if (!string.IsNullOrWhiteSpace(settings.LinkRedirectUrl)) body["redirect"] = settings.LinkRedirectUrl;
        using var document = await SendAsync(Request(HttpMethod.Post, "api/profiles/generateJWT", null, body), cancellationToken);
        return Uri.TryCreate(Text(document.RootElement, "url"), UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps
            ? url
            : throw new DomainRuleException("marketing_social_provider_error", "marketing_social_provider_error");
    }

    public async Task<IReadOnlyList<SocialAccount>> AccountsAsync(SocialCredential credential, CancellationToken cancellationToken = default)
    {
        using var document = await SendAsync(Request(HttpMethod.Get, "api/user", credential.Secret), cancellationToken);
        var root = document.RootElement;
        if (!root.TryGetProperty("activeSocialAccounts", out var active) || active.ValueKind != JsonValueKind.Array) return [];
        var names = root.TryGetProperty("displayNames", out var display) && display.ValueKind == JsonValueKind.Array
            ? display.EnumerateArray().Where(e => Text(e, "platform") is not null).GroupBy(e => Text(e, "platform")!).ToDictionary(g => g.Key, g => g.First())
            : [];
        return active.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
            .Select(platform => names.TryGetValue(platform, out var info)
                ? new SocialAccount(platform, Text(info, "displayName"), Text(info, "username"), Text(info, "profileUrl"))
                : new SocialAccount(platform, null, null, null))
            .ToList();
    }

    // Ayrshare's idempotency key (the post id) makes a repeated call harmless: no checkpoint is needed and the link is not sent.
    public async Task<SocialPublishResult> PublishAsync(SocialCredential credential, SocialPublishRequest request, ISocialPublishProgress progress,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["post"] = request.Caption,
            ["platforms"] = request.Platforms,
            ["idempotencyKey"] = request.IdempotencyKey,
        };
        if (request.MediaUrls.Count > 0) body["mediaUrls"] = request.MediaUrls;

        JsonDocument document;
        try
        {
            document = await SendAsync(Request(HttpMethod.Post, "api/post", credential.Secret, body), cancellationToken);
        }
        catch (DomainRuleException ex) when (ex.Code == "marketing_social_provider_error")
        {
            return SocialPublishResult.AllPending(request.Platforms);
        }

        using (document)
        {
            var root = document.RootElement;
            // With a Profile-Key the answer wraps the result in "posts".
            var result = root.TryGetProperty("posts", out var posts) && posts.ValueKind == JsonValueKind.Array && posts.GetArrayLength() > 0 ? posts[0] : root;
            var outcomes = new Dictionary<string, SocialPlatformResult>(StringComparer.OrdinalIgnoreCase);
            if (result.TryGetProperty("postIds", out var ids) && ids.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in ids.EnumerateArray())
                {
                    if (Text(entry, "platform") is not { } platform) continue;
                    var ok = string.Equals(Text(entry, "status"), "success", StringComparison.OrdinalIgnoreCase);
                    outcomes[platform] = new SocialPlatformResult(platform, ok, Text(entry, "postUrl"), ok ? null : "rejected");
                }
            }

            if (result.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
            {
                foreach (var error in errors.EnumerateArray())
                {
                    var platform = Text(error, "platform");
                    var code = Code(error);
                    foreach (var name in platform is null ? request.Platforms : [platform])
                        if (!outcomes.TryGetValue(name, out var known) || !known.Success)
                            outcomes[name] = new SocialPlatformResult(name, false, null, code is null ? "rejected" : "ayrshare_" + code);
                }
            }

            foreach (var platform in request.Platforms.Where(p => !outcomes.ContainsKey(p)))
                outcomes[platform] = new SocialPlatformResult(platform, false, null, "no_answer");

            return new SocialPublishResult(Text(result, "id"), request.Platforms.Select(p => outcomes[p]).ToList(), []);
        }
    }
}
