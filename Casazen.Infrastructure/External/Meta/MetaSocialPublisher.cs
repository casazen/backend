using System.Globalization;
using System.Text.Json;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.External.Meta;

// Facebook Page and Instagram professional account publishing with the Page token. Meta has no idempotency key, so each network has exactly one
// call that publishes («the dangerous call»): a checkpoint is saved before it and after it, and a run that finds it started but not confirmed
// looks for the post on the network before it ever calls again.
public sealed class MetaSocialPublisher(MetaGraphClient graph, IOptions<MetaSocialOptions> options, TimeProvider clock, ILogger<MetaSocialPublisher> logger)
    : ISocialPublisher
{
    public const string Facebook = "facebook";
    public const string Instagram = "instagram";
    private static readonly string[] Networks = [Instagram, Facebook];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan Soon = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Uncertain = TimeSpan.FromMinutes(2);

    // Instagram asks to poll a container calmly; the waits stay short so that one run stays well under the job's lock.
    public IReadOnlyList<TimeSpan> PollDelays { get; set; } =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(8)];

    public string Name => SocialOptions.Meta;

    public bool IsConfigured => options.Value.IsConfigured;

    public IReadOnlyList<string> Platforms => Networks;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private sealed record Step(SocialPlatformResult? Result, TimeSpan? After = null, bool Counts = true, bool Reconnect = false)
    {
        public static Step Done(string platform, string? url, string? postId) => new(new SocialPlatformResult(platform, true, url, null, postId));
        public static Step Fail(string platform, string code, bool reconnect = false) => new(new SocialPlatformResult(platform, false, null, code), Reconnect: reconnect);
        public static Step Wait(TimeSpan? after, bool counts) => new(null, after, counts);
    }

    private sealed class FacebookState
    {
        public List<string> PhotoIds { get; set; } = [];
        public DateTime? PublishStartedAt { get; set; }
        public string? PostId { get; set; }
        public string? Url { get; set; }
    }

    private sealed class InstagramState
    {
        public List<string> Children { get; set; } = [];
        public string? Container { get; set; }
        public DateTime? ContainerAt { get; set; }
        public DateTime? PublishStartedAt { get; set; }
        public string? MediaId { get; set; }
        public bool Published { get; set; }
        public string? Url { get; set; }
    }

    public async Task<IReadOnlyList<SocialAccount>> AccountsAsync(SocialCredential credential, CancellationToken cancellationToken = default)
    {
        var response = await graph.GetAsync("{page}", credential.ProviderRef ?? "", new Dictionary<string, string?>
        {
            ["fields"] = "id,name,link,instagram_business_account{id,username,name}",
        }, credential.Secret, cancellationToken);
        if (!response.Ok)
        {
            var outcome = response.Kind == MetaCallKind.GraphError ? MetaErrorMap.Of(response.Error) : MetaErrorMap.Unknown;
            if (outcome.Action == MetaErrorAction.Reconnect) throw new SocialReconnectRequiredException(outcome.Code);
            throw new DomainRuleException("marketing_social_provider_error", "marketing_social_provider_error");
        }

        return AccountsOf(response.Body);
    }

    public static IReadOnlyList<SocialAccount> AccountsOf(JsonElement page)
    {
        var accounts = new List<SocialAccount> { new(Facebook, Text(page, "name"), null, HttpsUrl(Text(page, "link"), "facebook.com")) };
        if (page.TryGetProperty("instagram_business_account", out var ig) && ig.ValueKind == JsonValueKind.Object && Text(ig, "id") is { } igId)
        {
            var username = Text(ig, "username");
            accounts.Add(new SocialAccount(Instagram, Text(ig, "name") ?? username, username,
                username is null ? null : $"https://www.instagram.com/{Uri.EscapeDataString(username)}/", igId));
        }

        return accounts;
    }

    public async Task<SocialPublishResult> PublishAsync(SocialCredential credential, SocialPublishRequest request, ISocialPublishProgress progress,
        CancellationToken cancellationToken = default)
    {
        var results = new List<SocialPlatformResult>();
        var pending = new List<string>();
        TimeSpan? after = null;
        var counts = false;
        var reconnect = false;
        foreach (var platform in request.Platforms)
        {
            var step = platform switch
            {
                Facebook => await FacebookAsync(credential, request, progress, cancellationToken),
                Instagram => await InstagramAsync(credential, request, progress, cancellationToken),
                _ => Step.Fail(platform, "marketing_social_platform_invalid"),
            };
            reconnect |= step.Reconnect;
            if (step.Result is not null)
            {
                results.Add(step.Result);
                continue;
            }

            pending.Add(platform);
            counts |= step.Counts;
            if (step.After is { } wait && (after is null || wait > after)) after = wait;
        }

        return new SocialPublishResult(results.FirstOrDefault(r => r.Success)?.PostId, results, pending, after, counts || pending.Count == 0, reconnect);
    }

    private async Task<Step> FacebookAsync(SocialCredential credential, SocialPublishRequest request, ISocialPublishProgress progress,
        CancellationToken ct)
    {
        var page = credential.ProviderRef;
        if (string.IsNullOrEmpty(page)) return Step.Fail(Facebook, "marketing_social_not_linked");
        var state = Load<FacebookState>(progress.Get(Facebook));
        if (state.PostId is not null) return Step.Done(Facebook, state.Url ?? FacebookFallback(state.PostId), state.PostId);

        if (state.PublishStartedAt is { } started)
        {
            var found = await FindFacebookPostAsync(page, credential.Secret, request.Caption, started, ct);
            if (found.Failed) return Step.Wait(Soon, counts: true);
            if (found.PostId is not null)
            {
                state.PostId = found.PostId;
                state.Url = found.Url ?? FacebookFallback(found.PostId);
                await SaveAsync(progress, Facebook, state, ct);
                logger.LogInformation("Meta Facebook post found on the Page after an uncertain call: not published again");
                return Step.Done(Facebook, state.Url, state.PostId);
            }

            if (Now - started < TimeSpan.FromMinutes(5)) return Step.Wait(Soon, counts: false);
            state.PublishStartedAt = null;
            await SaveAsync(progress, Facebook, state, ct);
        }

        var media = request.MediaUrls;
        if (media.Count > 1)
        {
            for (var i = state.PhotoIds.Count; i < media.Count; i++)
            {
                var upload = await graph.PostAsync("{page}/photos(unpublished)", $"{page}/photos", new Dictionary<string, string?>
                {
                    ["url"] = media[i],
                    ["published"] = "false",
                }, credential.Secret, ct);
                if (!upload.Ok || upload.Text("id") is not { } photoId) return Definite(Facebook, upload);
                state.PhotoIds.Add(photoId);
                await SaveAsync(progress, Facebook, state, ct);
            }
        }

        state.PublishStartedAt = Now;
        await SaveAsync(progress, Facebook, state, ct);
        MetaGraphResponse response;
        if (media.Count == 0)
        {
            response = await graph.PostAsync("{page}/feed", $"{page}/feed", new Dictionary<string, string?>
            {
                ["message"] = request.Caption,
                ["link"] = request.Link,
            }, credential.Secret, ct);
        }
        else if (media.Count == 1)
        {
            response = await graph.PostAsync("{page}/photos", $"{page}/photos", new Dictionary<string, string?>
            {
                ["url"] = media[0],
                ["caption"] = request.Caption,
                ["published"] = "true",
            }, credential.Secret, ct);
        }
        else
        {
            var form = new Dictionary<string, string?> { ["message"] = request.Caption };
            for (var i = 0; i < state.PhotoIds.Count; i++)
                form[$"attached_media[{i}]"] = JsonSerializer.Serialize(new Dictionary<string, string> { ["media_fbid"] = state.PhotoIds[i] });
            response = await graph.PostAsync("{page}/feed(attached_media)", $"{page}/feed", form, credential.Secret, ct);
        }

        if (response.Ok && (media.Count == 1 ? response.Text("post_id") ?? response.Text("id") : response.Text("id")) is { } postId)
        {
            state.PostId = postId;
            await SaveAsync(progress, Facebook, state, ct);
            state.Url = await FacebookPermalinkAsync(postId, credential.Secret, ct);
            await SaveAsync(progress, Facebook, state, ct);
            return Step.Done(Facebook, state.Url, postId);
        }

        var outcome = response.Kind == MetaCallKind.GraphError ? MetaErrorMap.Of(response.Error) : MetaErrorMap.Unknown;
        if (outcome.Action is MetaErrorAction.Temporary or MetaErrorAction.Duplicate || response.Ok)
        {
            logger.LogWarning("Meta Facebook publish uncertain ({Code}): the Page is checked before any new call", outcome.Code);
            return Step.Wait(outcome.Action == MetaErrorAction.Duplicate ? Soon : Uncertain, counts: outcome.Action != MetaErrorAction.Duplicate);
        }

        state.PublishStartedAt = null;
        await SaveAsync(progress, Facebook, state, ct);
        return Definite(Facebook, response);
    }

    private async Task<(bool Failed, string? PostId, string? Url)> FindFacebookPostAsync(string page, string token, string caption, DateTime started,
        CancellationToken ct)
    {
        var since = new DateTimeOffset(started, TimeSpan.Zero).ToUnixTimeSeconds() - 120;
        foreach (var edge in new[] { "published_posts", "feed" })
        {
            var response = await graph.GetAsync("{page}/" + edge, $"{page}/{edge}", new Dictionary<string, string?>
            {
                ["fields"] = "id,message,created_time,permalink_url",
                ["since"] = since.ToString(CultureInfo.InvariantCulture),
                ["limit"] = "25",
            }, token, ct);
            if (!response.Ok) continue;
            if (!response.Body.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return (false, null, null);
            foreach (var post in data.EnumerateArray())
                if (Normalize(Text(post, "message")) == Normalize(caption) && Text(post, "id") is { } id)
                    return (false, id, HttpsUrl(Text(post, "permalink_url"), "facebook.com"));
            return (false, null, null);
        }

        return (true, null, null);
    }

    private async Task<string> FacebookPermalinkAsync(string postId, string token, CancellationToken ct)
    {
        var response = await graph.GetAsync("{post}", postId, new Dictionary<string, string?> { ["fields"] = "permalink_url" }, token, ct);
        return (response.Ok ? HttpsUrl(response.Text("permalink_url"), "facebook.com") : null) ?? FacebookFallback(postId);
    }

    private static string FacebookFallback(string postId) => $"https://www.facebook.com/{Uri.EscapeDataString(postId)}";

    private async Task<Step> InstagramAsync(SocialCredential credential, SocialPublishRequest request, ISocialPublishProgress progress,
        CancellationToken ct)
    {
        var ig = credential.InstagramAccountId;
        if (string.IsNullOrEmpty(ig)) return Step.Fail(Instagram, "marketing_social_not_linked");
        if (request.MediaUrls.Count == 0) return Step.Fail(Instagram, "marketing_social_media_required");
        var token = credential.Secret;
        var state = Load<InstagramState>(progress.Get(Instagram));
        if (state.MediaId is not null || state.Published) return Step.Done(Instagram, state.Url, state.MediaId);

        if (state.Container is not null && state.PublishStartedAt is null && state.ContainerAt < Now.AddHours(-23))
        {
            state.Container = null;
            state.Children.Clear();
            await SaveAsync(progress, Instagram, state, ct);
        }

        if (state.PublishStartedAt is { } started && state.Container is { } published)
        {
            var status = await ContainerStatusAsync(published, token, ct);
            switch (status)
            {
                case null:
                    return Step.Wait(Soon, counts: true);
                case "PUBLISHED":
                    var found = await FindInstagramMediaAsync(ig, token, request.Caption, started, ct);
                    if (found.MediaId is null && Now - started < TimeSpan.FromMinutes(10)) return Step.Wait(Soon, counts: false);
                    state.MediaId = found.MediaId;
                    state.Published = true;
                    state.Url = found.Url;
                    await SaveAsync(progress, Instagram, state, ct);
                    logger.LogInformation("Meta Instagram container already published after an uncertain call: not published again");
                    return Step.Done(Instagram, state.Url, state.MediaId);
                case "FINISHED":
                    state.PublishStartedAt = null;
                    await SaveAsync(progress, Instagram, state, ct);
                    break;
                case "ERROR" or "EXPIRED":
                    state.PublishStartedAt = null;
                    state.Container = null;
                    state.Children.Clear();
                    await SaveAsync(progress, Instagram, state, ct);
                    break;
                default:
                    return Step.Wait(Soon, counts: false);
            }
        }

        if (state.Container is null)
        {
            var created = await CreateContainerAsync(ig, token, request, state, progress, ct);
            if (created is not null) return created;
        }

        var ready = await WaitForContainerAsync(state, token, ct);
        if (ready is not null)
        {
            if (ready.Result is not null || ready.Counts)
            {
                state.Container = null;
                state.Children.Clear();
                await SaveAsync(progress, Instagram, state, ct);
            }

            return ready;
        }

        var limit = await graph.GetAsync("{ig}/content_publishing_limit", $"{ig}/content_publishing_limit",
            new Dictionary<string, string?> { ["fields"] = "quota_usage,config" }, token, ct);
        if (limit.Ok && QuotaReached(limit.Body)) return Step.Fail(Instagram, "meta_daily_limit");

        state.PublishStartedAt = Now;
        await SaveAsync(progress, Instagram, state, ct);
        var response = await graph.PostAsync("{ig}/media_publish", $"{ig}/media_publish",
            new Dictionary<string, string?> { ["creation_id"] = state.Container }, token, ct);
        if (response.Ok && response.Text("id") is { } mediaId)
        {
            state.MediaId = mediaId;
            state.Published = true;
            await SaveAsync(progress, Instagram, state, ct);
            if (response.Body.TryGetProperty("config_issue", out _))
                logger.LogInformation("Meta Instagram published with a configuration issue (caption or tags not attached)");
            var permalink = await graph.GetAsync("{media}", mediaId, new Dictionary<string, string?> { ["fields"] = "permalink" }, token, ct);
            state.Url = permalink.Ok ? HttpsUrl(permalink.Text("permalink"), "instagram.com") : null;
            await SaveAsync(progress, Instagram, state, ct);
            return Step.Done(Instagram, state.Url, mediaId);
        }

        var outcome = response.Kind == MetaCallKind.GraphError ? MetaErrorMap.Of(response.Error) : MetaErrorMap.Unknown;
        switch (outcome.Action)
        {
            case MetaErrorAction.Temporary or MetaErrorAction.Duplicate:
                logger.LogWarning("Meta Instagram publish uncertain ({Code}): the container is checked before any new call", outcome.Code);
                return Step.Wait(Uncertain, counts: true);
            case MetaErrorAction.NotReady:
                state.PublishStartedAt = null;
                await SaveAsync(progress, Instagram, state, ct);
                return Step.Wait(Soon, counts: false);
            case MetaErrorAction.ContainerExpired:
                state.PublishStartedAt = null;
                state.Container = null;
                state.Children.Clear();
                await SaveAsync(progress, Instagram, state, ct);
                return Step.Wait(Soon, counts: true);
            default:
                state.PublishStartedAt = null;
                await SaveAsync(progress, Instagram, state, ct);
                return Definite(Instagram, response);
        }
    }

    private async Task<Step?> CreateContainerAsync(string ig, string token, SocialPublishRequest request, InstagramState state,
        ISocialPublishProgress progress, CancellationToken ct)
    {
        MetaGraphResponse response;
        if (request.MediaUrls.Count == 1)
        {
            response = await graph.PostAsync("{ig}/media", $"{ig}/media", new Dictionary<string, string?>
            {
                ["image_url"] = request.MediaUrls[0],
                ["caption"] = request.Caption,
            }, token, ct);
        }
        else
        {
            for (var i = state.Children.Count; i < request.MediaUrls.Count; i++)
            {
                var child = await graph.PostAsync("{ig}/media(carousel_item)", $"{ig}/media", new Dictionary<string, string?>
                {
                    ["image_url"] = request.MediaUrls[i],
                    ["is_carousel_item"] = "true",
                }, token, ct);
                if (!child.Ok || child.Text("id") is not { } childId) return ContainerFailure(child);
                state.Children.Add(childId);
                await SaveAsync(progress, Instagram, state, ct);
            }

            response = await graph.PostAsync("{ig}/media(carousel)", $"{ig}/media", new Dictionary<string, string?>
            {
                ["media_type"] = "CAROUSEL",
                ["children"] = string.Join(',', state.Children),
                ["caption"] = request.Caption,
            }, token, ct);
        }

        if (!response.Ok || response.Text("id") is not { } container) return ContainerFailure(response);
        state.Container = container;
        state.ContainerAt = Now;
        await SaveAsync(progress, Instagram, state, ct);
        return null;
    }

    private static Step ContainerFailure(MetaGraphResponse response)
    {
        var outcome = response.Kind == MetaCallKind.GraphError ? MetaErrorMap.Of(response.Error) : MetaErrorMap.Unknown;
        return outcome.Action switch
        {
            MetaErrorAction.NotReady => Step.Wait(Soon, counts: false),
            MetaErrorAction.Temporary or MetaErrorAction.Duplicate => Step.Wait(null, counts: true),
            MetaErrorAction.RateLimited => Step.Wait(response.RegainAccessIn, counts: true),
            MetaErrorAction.Reconnect => Step.Fail(Instagram, outcome.Code, reconnect: true),
            _ => Step.Fail(Instagram, outcome.Code),
        };
    }

    // null: the container is ready to publish.
    private async Task<Step?> WaitForContainerAsync(InstagramState state, string token, CancellationToken ct)
    {
        foreach (var delay in PollDelays.Prepend(TimeSpan.Zero))
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            switch (await ContainerStatusAsync(state.Container!, token, ct))
            {
                case "FINISHED":
                    return null;
                case "ERROR":
                    return Step.Fail(Instagram, "meta_rejected");
                case "EXPIRED":
                    return Step.Wait(Soon, counts: true);
                case "PUBLISHED":
                    return Step.Fail(Instagram, "meta_unconfirmed");
            }
        }

        return Now - state.ContainerAt > TimeSpan.FromMinutes(15)
            ? Step.Fail(Instagram, "meta_container_timeout")
            : new Step(null, Soon, Counts: false);
    }

    private async Task<string?> ContainerStatusAsync(string container, string token, CancellationToken ct)
    {
        var response = await graph.GetAsync("{container}", container, new Dictionary<string, string?> { ["fields"] = "status_code" }, token, ct);
        return response.Ok ? response.Text("status_code") ?? "IN_PROGRESS" : null;
    }

    private async Task<(string? MediaId, string? Url)> FindInstagramMediaAsync(string ig, string token, string caption, DateTime started,
        CancellationToken ct)
    {
        var response = await graph.GetAsync("{ig}/media", $"{ig}/media", new Dictionary<string, string?>
        {
            ["fields"] = "id,caption,timestamp,permalink",
            ["limit"] = "10",
        }, token, ct);
        if (!response.Ok || !response.Body.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return (null, null);
        foreach (var media in data.EnumerateArray())
        {
            if (Normalize(Text(media, "caption")) != Normalize(caption)) continue;
            if (DateTime.TryParse(Text(media, "timestamp"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) && at < started.AddMinutes(-2))
                continue;
            return (Text(media, "id"), HttpsUrl(Text(media, "permalink"), "instagram.com"));
        }

        return (null, null);
    }

    private static bool QuotaReached(JsonElement body)
    {
        if (!body.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0) return false;
        var first = data[0];
        return first.TryGetProperty("quota_usage", out var usage) && usage.TryGetInt32(out var used) &&
               first.TryGetProperty("config", out var config) && config.TryGetProperty("quota_total", out var total) && total.TryGetInt32(out var max) &&
               max > 0 && used >= max;
    }

    private static Step Definite(string platform, MetaGraphResponse response)
    {
        var outcome = response.Kind == MetaCallKind.GraphError ? MetaErrorMap.Of(response.Error) : MetaErrorMap.Unknown;
        return outcome.Action switch
        {
            MetaErrorAction.Temporary or MetaErrorAction.NotReady or MetaErrorAction.Duplicate => Step.Wait(null, counts: true),
            MetaErrorAction.RateLimited => Step.Wait(response.RegainAccessIn, counts: true),
            MetaErrorAction.Reconnect => Step.Fail(platform, outcome.Code, reconnect: true),
            _ => Step.Fail(platform, outcome.Code),
        };
    }

    private static T Load<T>(string? json) where T : new()
    {
        if (string.IsNullOrWhiteSpace(json)) return new T();
        try
        {
            return JsonSerializer.Deserialize<T>(json, Json) ?? new T();
        }
        catch (JsonException)
        {
            return new T();
        }
    }

    private static Task SaveAsync<T>(ISocialPublishProgress progress, string platform, T state, CancellationToken ct) =>
        progress.SaveAsync(platform, JsonSerializer.Serialize(state, Json), ct);

    private static string Normalize(string? text) => (text ?? "").Replace("\r\n", "\n").Trim();

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? value.ToString() : null;

    private static string? HttpsUrl(string? url, string domain) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host == domain || uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
            ? uri.AbsoluteUri : null;
}
