using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External.Meta;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public record SocialStatus(bool Configured, bool Connected, IReadOnlyList<SocialAccount> Accounts, bool CanManage, DateTime? CheckedAt,
    string? Provider = null, IReadOnlyList<string>? Platforms = null, bool ReconnectRequired = false, string ConnectMode = "popup",
    int ScheduledPosts = 0, string? LastError = null);
public record PublishSocialRequest(IReadOnlyList<string>? Platforms, DateTime? ScheduledAt, string? ReturnPath = null);
public record SocialPostView(Guid Id, Guid AssetId, IReadOnlyList<string> Platforms, string Status, DateTime? ScheduledAt, DateTime? PublishedAt,
    IReadOnlyList<SocialPlatformResult> Results, string? Error, DateTime CreatedAt, string? Link = null);

// Outcome: "publishing", "scheduled", or "connect_required" with the address of the Facebook login, opened by the browser in the same tab.
public record SocialPublishResponse(string Outcome, SocialPostView? Post, string? AuthorizeUrl);
public record SocialConnectResponse(string Url, string Mode);
public record MetaPublishOutcome(string Outcome, SocialPostView? Post, string? Error);

// State: "pick" (choose the Page), "done" (connected; Publish is the outcome of the «Pubblica» that started the login) or "none".
public record MetaLinkView(string State, IReadOnlyList<MetaPageCandidate> Candidates, SocialStatus? Status, MetaPublishOutcome? Publish,
    string? ReturnPath);

public sealed record SocialRunOutcome(bool RunAgain, TimeSpan? After = null, bool CountsAsAttempt = true)
{
    public static readonly SocialRunOutcome Done = new(false);
}

public sealed partial class MarketingSocialService(
    AppDbContext db,
    SocialPublishers publishers,
    IBackgroundJobClient jobs,
    IFeatureFlags flags,
    TimeProvider clock,
    ILogger<MarketingSocialService> logger,
    MetaSocialConnector? connector = null,
    SocialMediaPreparer? media = null,
    IPushNotificationService? push = null,
    INotificationPreferenceService? notificationPreferences = null,
    IConfiguration? configuration = null)
{
    public const string ConnectRequired = "connect_required";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static DomainRuleException Invalid(string code) => new(code, code);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private static IReadOnlyList<SocialAccount> AccountsOf(MarketingSocialConnection? connection) =>
        connection is null ? [] : JsonSerializer.Deserialize<List<SocialAccount>>(connection.AccountsJson, Json) ?? [];

    private static SocialCredential Credential(MarketingSocialConnection connection) =>
        new(connection.ProfileKey, connection.ProviderRef, connection.InstagramAccountId);

    private bool MetaConnects => connector is not null && publishers.Default?.Name == SocialOptions.Meta;

    public async Task<SocialStatus> StatusAsync(HostScope scope, bool refresh, CancellationToken ct)
    {
        var connection = await db.MarketingSocialConnections.SingleOrDefaultAsync(c => c.OrgId == scope.OrgId, ct);
        var publisher = connection is null ? null : publishers.For(connection.Provider);
        if (connection is not null && publisher is not null && connection.ReconnectRequiredAt is null &&
            (refresh || connection.CheckedAt is null || connection.CheckedAt < Now.AddHours(-6)))
            await RefreshAccountsAsync(connection, publisher, ct);

        var fallback = publishers.Default;
        var effective = publisher ?? fallback;
        var linked = AccountsOf(connection);
        var reconnect = connection?.ReconnectRequiredAt is not null;
        var scheduled = connection is null ? 0
            : await db.MarketingSocialPosts.CountAsync(p => p.OrgId == scope.OrgId && p.Status == SocialPostStatus.Scheduled, ct);
        return new SocialStatus(
            Configured: effective is not null,
            Connected: publisher is not null && !reconnect && linked.Count > 0,
            Accounts: linked,
            CanManage: scope.IsOrgWide,
            CheckedAt: connection?.CheckedAt,
            Provider: publisher?.Name ?? fallback?.Name,
            Platforms: effective?.Platforms ?? [],
            ReconnectRequired: reconnect,
            ConnectMode: effective?.Name == SocialOptions.Meta ? "redirect" : "popup",
            ScheduledPosts: scheduled,
            LastError: connection?.LastError);
    }

    // A temporary error of the provider keeps the accounts known before: the status never fails because a network is slow.
    private async Task RefreshAccountsAsync(MarketingSocialConnection connection, ISocialPublisher publisher, CancellationToken ct)
    {
        try
        {
            var accounts = (await publisher.AccountsAsync(Credential(connection), ct)).Where(a => MarketingChannels.IsSocial(a.Platform)).ToList();
            if (publisher.Name == SocialOptions.Meta)
            {
                if (!MetaSocialConnector.InstagramScopes.All(s => (connection.Scopes ?? "").Split(',').Contains(s)))
                    accounts.RemoveAll(a => a.Platform == MarketingChannels.Instagram);
                connection.InstagramAccountId = accounts.FirstOrDefault(a => a.Platform == MarketingChannels.Instagram)?.ExternalId;
            }

            connection.AccountsJson = JsonSerializer.Serialize(accounts, Json);
            connection.CheckedAt = Now;
        }
        catch (SocialReconnectRequiredException e)
        {
            MarkReconnect(connection, e.Code);
        }
        catch (DomainRuleException e) when (e.Code == "marketing_social_provider_error")
        {
            logger.LogWarning("Social accounts of org {OrgId} not refreshed: provider unreachable, the known ones are kept", connection.OrgId);
            return;
        }

        await db.SaveChangesAsync(ct);
    }

    private void MarkReconnect(MarketingSocialConnection connection, string code)
    {
        connection.ReconnectRequiredAt ??= Now;
        connection.LastError = code.Length > 100 ? code[..100] : code;
        logger.LogWarning("Social connection of org {OrgId} needs a new login ({Code})", connection.OrgId, code);
    }

    public async Task<SocialConnectResponse> ConnectAsync(HostScope scope, string? userId, CancellationToken ct)
    {
        if (!scope.IsOrgWide) throw new DomainForbiddenException("marketing_social_org_only", "marketing_social_org_only");
        var publisher = publishers.Default ?? throw Invalid("marketing_social_unavailable");
        var connection = await db.MarketingSocialConnections.SingleOrDefaultAsync(c => c.OrgId == scope.OrgId, ct);
        if (publisher.Name == SocialOptions.Meta && connector is not null)
        {
            if (string.IsNullOrEmpty(userId)) throw new DomainForbiddenException("marketing_social_org_only", "marketing_social_org_only");
            var url = await connector.StartAsync(scope, userId, null, reconnect: connection?.ReconnectRequiredAt is not null, ct);
            return new SocialConnectResponse(url, "redirect");
        }

        if (publisher is not IHostedSocialLink hosted) throw Invalid("marketing_social_unavailable");
        if (connection is null || connection.Provider != publisher.Name)
        {
            // The title names the organization by its id only: the provider is a sub-processor and needs no name of the host.
            var profile = await hosted.CreateProfileAsync($"casazen-{scope.OrgId:N}", ct);
            if (connection is null)
            {
                connection = new MarketingSocialConnection { OrgId = scope.OrgId, CreatedAt = Now };
                db.MarketingSocialConnections.Add(connection);
            }

            connection.Provider = publisher.Name;
            connection.ProfileKey = profile.ProfileKey;
            connection.ProviderRef = profile.ProviderRef;
            connection.InstagramAccountId = null;
            connection.ExternalUserId = null;
            connection.ReconnectRequiredAt = null;
            connection.LastError = null;
            connection.AccountsJson = "[]";
        }

        connection.CheckedAt = null;
        await db.SaveChangesAsync(ct);
        return new SocialConnectResponse((await hosted.LinkUrlAsync(connection.ProfileKey, ct)).AbsoluteUri, "popup");
    }

    // The stored tokens and the chosen Page and Instagram account go with the row. Scheduled posts stay: they leave if the host connects again
    // in time, otherwise they fail with marketing_social_unavailable (the host is warned before).
    public async Task DisconnectAsync(HostScope scope, CancellationToken ct)
    {
        if (!scope.IsOrgWide) throw new DomainForbiddenException("marketing_social_org_only", "marketing_social_org_only");
        var connection = await db.MarketingSocialConnections.SingleOrDefaultAsync(c => c.OrgId == scope.OrgId, ct);
        if (connection is null) return;
        if (connector is not null)
        {
            try
            {
                await connector.RevokeAsync(connection, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("Meta permissions of org {OrgId} not revoked ({Error}); the connection is deleted anyway", scope.OrgId, e.GetType().Name);
            }
        }

        db.MarketingSocialConnections.Remove(connection);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Social connection of org {OrgId} ({Provider}) removed by the host", scope.OrgId, connection.Provider);
    }

    // Publishing is the approval. Text and photos are frozen at the request, as the host saw them in the preview, and the content cannot
    // change until the post leaves or is cancelled. Without a valid Meta connection the request is checked and kept on a link session: it runs
    // by itself once the host has logged in and the Page is chosen.
    public async Task<SocialPublishResponse> PublishAsync(HostScope scope, MarketingStudio studio, Guid assetId, PublishSocialRequest request,
        string? userId, CancellationToken ct)
    {
        var connection = await db.MarketingSocialConnections.SingleOrDefaultAsync(c => c.OrgId == scope.OrgId, ct);
        var publisher = connection is null ? null : publishers.For(connection.Provider);
        var usable = publisher is not null && connection!.ReconnectRequiredAt is null;
        if (!usable)
        {
            if (!MetaConnects)
                throw Invalid(connection?.ReconnectRequiredAt is not null ? "marketing_social_reconnect_required" : "marketing_social_unavailable");
            var checkedRequest = await ValidateAsync(scope, studio, assetId, request, publishers.Default!, linked: null, ct);
            if (!scope.IsOrgWide || string.IsNullOrEmpty(userId))
                throw new DomainForbiddenException("marketing_social_org_only", "marketing_social_org_only");
            var url = await connector!.StartAsync(scope, userId,
                new MetaPendingPublish(assetId, checkedRequest.Platforms, request.ScheduledAt, SafeReturnPath(request.ReturnPath)),
                reconnect: connection?.ReconnectRequiredAt is not null, ct);
            logger.LogInformation("Social post of asset {AssetId}: Meta login needed first, the request waits for it", assetId);
            return new SocialPublishResponse(ConnectRequired, null, url);
        }

        var status = await StatusAsync(scope, refresh: false, ct);
        if (status.ReconnectRequired)
            return await PublishAsync(scope, studio, assetId, request, userId, ct);
        var valid = await ValidateAsync(scope, studio, assetId, request, publisher!, status.Accounts, ct);
        var post = await CreatePostAsync(scope, valid, publisher!.Name, request.ScheduledAt, userId, ct);
        return new SocialPublishResponse(post.Status == SocialPostStatus.Scheduled ? "scheduled" : "publishing", View(post), null);
    }

    private sealed record ValidRequest(MarketingAsset Asset, List<string> Platforms, MarketingCreative Creative, string Caption);

    private async Task<ValidRequest> ValidateAsync(HostScope scope, MarketingStudio studio, Guid assetId, PublishSocialRequest request,
        ISocialPublisher publisher, IReadOnlyList<SocialAccount>? linked, CancellationToken ct)
    {
        var asset = await studio.Assets(scope).SingleOrDefaultAsync(a => a.Id == assetId, ct) ?? throw MarketingStudio.AssetNotFound();
        if (!MarketingChannels.IsSocial(asset.Channel)) throw Invalid("marketing_social_channel_required");
        if (await db.MarketingSocialPosts.AnyAsync(p => p.OrgId == scope.OrgId && p.AssetId == assetId &&
                (p.Status == SocialPostStatus.Scheduled || p.Status == SocialPostStatus.Publishing), ct))
            throw new DomainConflictException("marketing_asset_scheduled", "marketing_asset_scheduled");

        var platforms = (request.Platforms is { Count: > 0 } chosen ? chosen : [asset.Channel])
            .Select(p => p.Trim().ToLowerInvariant()).Distinct().ToList();
        if (platforms.Any(p => !MarketingChannels.IsSocial(p) || !publisher.Platforms.Contains(p) ||
            studio.DirectPublishingOnly && !MarketingChannels.IsMeta(p))) throw Invalid("marketing_social_platform_invalid");
        if (linked is not null && platforms.Any(p => linked.All(a => a.Platform != p))) throw Invalid("marketing_social_not_linked");

        var creative = MarketingStudio.CreativeOf(asset);
        var caption = MarketingChannelRules.Caption(creative);
        if (string.IsNullOrWhiteSpace(caption) || platforms.Any(p => caption.Length > MarketingChannelRules.CaptionMax(p)))
            throw Invalid("marketing_body_too_long");
        if (platforms.Contains(MarketingChannels.Instagram) && creative.Media.Count == 0)
            throw Invalid("marketing_social_media_required");
        if (platforms.Any(p => creative.Media.Count > MarketingChannelRules.MediaMax(p)))
            throw Invalid("marketing_media_invalid");

        var now = Now;
        if (request.ScheduledAt is { } at && (at <= now.AddMinutes(1) || at > now.AddDays(180)))
            throw Invalid("invalid_schedule_time");
        return new ValidRequest(asset, platforms, creative, caption);
    }

    private async Task<MarketingSocialPost> CreatePostAsync(HostScope scope, ValidRequest valid, string provider, DateTime? scheduledAt, string? userId,
        CancellationToken ct)
    {
        var (asset, platforms, creative, caption) = valid;
        var photos = media is null ? creative.Media : await media.PrepareAsync(scope.OrgId, provider, platforms, creative.Media, ct);
        // Facebook gets the clean public page with its utm tags, never the API tracking address; Instagram captions take no link.
        var link = provider == SocialOptions.Meta && platforms.Contains(MarketingChannels.Facebook) && photos.Count == 0 && asset.Destination is not null
            ? MarketingStudio.TaggedDestination(asset) : null;
        var now = Now;
        var post = new MarketingSocialPost
        {
            OrgId = scope.OrgId,
            AssetId = asset.Id,
            PropertyId = asset.PropertyId,
            Platforms = string.Join(',', platforms),
            Provider = provider,
            Status = scheduledAt is null ? SocialPostStatus.Publishing : SocialPostStatus.Scheduled,
            Caption = caption,
            MediaUrlsJson = JsonSerializer.Serialize(photos, Json),
            Link = link,
            ScheduledAt = scheduledAt,
            CreatedBy = userId,
            CreatedAt = now,
        };
        asset.ApprovedAt ??= now;
        db.MarketingSocialPosts.Add(post);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.Entry(post).State = EntityState.Detached;
            throw new DomainConflictException("marketing_asset_scheduled", "marketing_asset_scheduled");
        }

        try
        {
            if (scheduledAt is { } when)
                jobs.Schedule<Jobs.SocialPostPublishJob>(j => j.PublishAsync(post.OrgId, post.Id, 0, CancellationToken.None), when);
            else
                jobs.Enqueue<Jobs.SocialPostPublishJob>(j => j.PublishAsync(post.OrgId, post.Id, 0, CancellationToken.None));
        }
        catch
        {
            post.Status = SocialPostStatus.Failed;
            post.Error = "marketing_social_queue_error";
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        logger.LogInformation("Social post {PostId} of asset {AssetId} requested for {Platforms} (scheduled: {Scheduled})",
            post.Id, asset.Id, post.Platforms, post.ScheduledAt is not null);
        return post;
    }

    // Only a path of the web app comes back from the login: never a URL, so the callback cannot send the host elsewhere.
    public static string? SafeReturnPath(string? path) =>
        path is { Length: > 0 and <= 500 } && ReturnPathPattern().IsMatch(path) && !path.Contains("//", StringComparison.Ordinal) ? path : null;

    [GeneratedRegex(@"^/app/[A-Za-z0-9/_\-]*(\?[A-Za-z0-9=&_\-.%]*)?$")]
    private static partial Regex ReturnPathPattern();

    public async Task CancelAsync(HostScope scope, MarketingStudio studio, Guid postId, CancellationToken ct)
    {
        var assets = studio.Assets(scope).Select(a => a.Id);
        var visible = db.MarketingSocialPosts.Where(p => p.Id == postId && p.OrgId == scope.OrgId && assets.Contains(p.AssetId));
        var changed = await visible.Where(p => p.Status == SocialPostStatus.Scheduled)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, SocialPostStatus.Cancelled), ct);
        if (changed > 0) return;
        if (!await visible.AnyAsync(ct))
            throw new NotFoundException("social post not found") { Code = "marketing_social_post_not_found" };
        throw new DomainConflictException("marketing_social_not_cancellable", "marketing_social_not_cancellable");
    }

    public async Task<List<SocialPostView>> PostsAsync(HostScope scope, MarketingStudio studio, Guid? assetId, CancellationToken ct)
    {
        var assets = studio.Assets(scope).Select(a => a.Id);
        var rows = await db.MarketingSocialPosts.AsNoTracking()
            .Where(p => p.OrgId == scope.OrgId && assets.Contains(p.AssetId) && (assetId == null || p.AssetId == assetId))
            .OrderByDescending(p => p.CreatedAt).Take(100).ToListAsync(ct);
        return rows.Select(View).ToList();
    }

    public async Task<SocialRunOutcome> RunAsync(Guid postId, CancellationToken ct)
    {
        var post = await db.MarketingSocialPosts.SingleOrDefaultAsync(p => p.Id == postId, ct);
        if (post is null || post.Status is not (SocialPostStatus.Scheduled or SocialPostStatus.Publishing)) return SocialRunOutcome.Done;
        if (post.ScheduledAt is { } at && at > Now.AddMinutes(1)) return SocialRunOutcome.Done;

        var platforms = post.Platforms.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var access = await CommercialModuleAccess.ResolveAsync(db, post.OrgId, configuration, ct);
        var entitled = access.Modules.Contains("crm") ||
            access.Modules.Contains("social") && platforms.Length > 0 && platforms.All(MarketingChannels.IsMeta);
        if (!flags.IsEnabled(FeatureFlags.CrmMarketing) || !flags.IsEnabled(FeatureFlags.MarketingContentStudio) ||
            !flags.IsEnabled(FeatureFlags.MarketingSocialPublishing) || !entitled)
        {
            Fail(post, "marketing_social_disabled");
            await db.SaveChangesAsync(ct);
            await NotifyIfFailedAsync(post, ct);
            return SocialRunOutcome.Done;
        }

        var connection = await db.MarketingSocialConnections.SingleOrDefaultAsync(c => c.OrgId == post.OrgId, ct);
        var publisher = connection is null ? null : publishers.For(connection.Provider);
        if (connection is null || publisher is null || connection.ReconnectRequiredAt is not null ||
            post.Provider is { } frozen && frozen != connection.Provider)
        {
            Fail(post, connection?.ReconnectRequiredAt is not null ? "marketing_social_reconnect_required" : "marketing_social_unavailable");
            await db.SaveChangesAsync(ct);
            await NotifyIfFailedAsync(post, ct);
            return SocialRunOutcome.Done;
        }

        post.Status = SocialPostStatus.Publishing;
        post.Provider ??= connection.Provider;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogInformation("Social post {PostId} of org {OrgId} changed before publishing (cancelled): not published", post.Id, post.OrgId);
            return SocialRunOutcome.Done;
        }

        var known = ResultsOf(post).ToDictionary(r => r.Platform);
        var remaining = platforms.Where(p => !known.ContainsKey(p)).ToList();
        var photos = JsonSerializer.Deserialize<List<string>>(post.MediaUrlsJson, Json) ?? [];
        var result = await publisher.PublishAsync(Credential(connection),
            new SocialPublishRequest(post.Caption, remaining, photos, post.Id.ToString("N"), post.Link), new PostProgress(db, post), ct);
        if (result.ReconnectRequired)
            MarkReconnect(connection, result.Platforms.FirstOrDefault(r => !r.Success)?.Error ?? "meta_token_invalid");

        foreach (var outcome in result.Platforms) known[outcome.Platform] = outcome;
        var merged = platforms.Where(known.ContainsKey).Select(p => known[p]).ToList();
        post.ResultsJson = JsonSerializer.Serialize(merged, Json);
        post.ProviderPostId = result.ProviderPostId ?? post.ProviderPostId;
        if (result.Pending.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Social post {PostId} of org {OrgId}: {Pending} network(s) to run again", post.Id, post.OrgId, result.Pending.Count);
            return new SocialRunOutcome(true, result.RunAgainAfter, result.CountsAsAttempt);
        }

        Finish(post, merged);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Social post {PostId} of org {OrgId}: {Status} ({Published}/{Total})", post.Id, post.OrgId, post.Status,
            merged.Count(p => p.Success), merged.Count);
        await NotifyIfFailedAsync(post, ct);
        return SocialRunOutcome.Done;
    }

    // A network whose call that publishes was started and never confirmed is not marked as a plain error: the host checks the page before trying
    // again, because the post may be there.
    public async Task GiveUpAsync(Guid postId, CancellationToken ct, string? code = null)
    {
        var post = await db.MarketingSocialPosts.SingleOrDefaultAsync(p => p.Id == postId, ct);
        if (post is null || post.Status != SocialPostStatus.Publishing) return;
        var platforms = post.Platforms.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var known = ResultsOf(post).ToDictionary(r => r.Platform);
        var progress = JsonNode.Parse(post.ProgressJson) as JsonObject;
        foreach (var platform in platforms.Where(p => !known.ContainsKey(p)))
        {
            var state = progress?[platform] as JsonObject;
            var unconfirmed = state?["publishStartedAt"] is JsonValue && state["postId"] is null && state["mediaId"] is null;
            known[platform] = new SocialPlatformResult(platform, false, null, unconfirmed ? "meta_unconfirmed" : code ?? "marketing_social_provider_error");
        }

        var merged = platforms.Select(p => known[p]).ToList();
        post.ResultsJson = JsonSerializer.Serialize(merged, Json);
        Finish(post, merged);
        await db.SaveChangesAsync(ct);
        await NotifyIfFailedAsync(post, ct);
    }

    private void Finish(MarketingSocialPost post, IReadOnlyList<SocialPlatformResult> results)
    {
        var published = results.Count(p => p.Success);
        post.Status = published == 0 ? SocialPostStatus.Failed
            : published < results.Count ? SocialPostStatus.PartiallyPublished : SocialPostStatus.Published;
        post.PublishedAt = published > 0 ? Now : null;
        post.Error = published == results.Count ? null : results.First(p => !p.Success).Error;
    }

    private static IReadOnlyList<SocialPlatformResult> ResultsOf(MarketingSocialPost post) =>
        JsonSerializer.Deserialize<List<SocialPlatformResult>>(post.ResultsJson, Json) ?? [];

    private static void Fail(MarketingSocialPost post, string code)
    {
        post.Status = SocialPostStatus.Failed;
        post.Error = code;
    }

    public static SocialPostView View(MarketingSocialPost post) => new(
        post.Id,
        post.AssetId,
        post.Platforms.Split(',', StringSplitOptions.RemoveEmptyEntries),
        post.Status.ToString(),
        post.ScheduledAt,
        post.PublishedAt,
        ResultsOf(post),
        post.Error,
        post.CreatedAt,
        post.Link);

    private sealed class PostProgress(AppDbContext db, MarketingSocialPost post) : ISocialPublishProgress
    {
        public string? Get(string platform) =>
            (JsonNode.Parse(post.ProgressJson) as JsonObject)?[platform]?.ToJsonString();

        // Saved without the caller's token: the checkpoint written after a call that published must survive a cancellation.
        public async Task SaveAsync(string platform, string? stateJson, CancellationToken cancellationToken)
        {
            var progress = JsonNode.Parse(post.ProgressJson) as JsonObject ?? new JsonObject();
            progress[platform] = stateJson is null ? null : JsonNode.Parse(stateJson);
            post.ProgressJson = progress.ToJsonString();
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }
}
