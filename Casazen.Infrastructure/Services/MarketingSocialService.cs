using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public record SocialStatus(bool Configured, bool Connected, IReadOnlyList<SocialAccount> Accounts, bool CanManage, DateTime? CheckedAt);
public record PublishSocialRequest(IReadOnlyList<string>? Platforms, DateTime? ScheduledAt);
public record SocialPostView(Guid Id, Guid AssetId, IReadOnlyList<string> Platforms, string Status, DateTime? ScheduledAt, DateTime? PublishedAt,
    IReadOnlyList<SocialPlatformResult> Results, string? Error, DateTime CreatedAt);

public sealed class MarketingSocialService(
    AppDbContext db,
    ISocialPublisher publisher,
    IBackgroundJobClient jobs,
    IFeatureFlags flags,
    TimeProvider clock,
    ILogger<MarketingSocialService> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static DomainRuleException Invalid(string code) => new(code, code);

    private static IReadOnlyList<SocialAccount> AccountsOf(MarketingSocialConnection? connection) =>
        connection is null ? [] : JsonSerializer.Deserialize<List<SocialAccount>>(connection.AccountsJson, Json) ?? [];

    public async Task<SocialStatus> StatusAsync(HostScope scope, bool refresh, CancellationToken ct)
    {
        var connection = await db.MarketingSocialConnections.SingleOrDefaultAsync(c => c.OrgId == scope.OrgId, ct);
        if (connection is not null && publisher.IsConfigured &&
            (refresh || connection.CheckedAt is null || connection.CheckedAt < clock.GetUtcNow().UtcDateTime.AddHours(-6)))
        {
            var accounts = (await publisher.AccountsAsync(connection.ProfileKey, ct)).Where(a => MarketingChannels.IsSocial(a.Platform)).ToList();
            connection.AccountsJson = JsonSerializer.Serialize(accounts, Json);
            connection.CheckedAt = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
        }

        var linked = AccountsOf(connection);
        return new SocialStatus(publisher.IsConfigured, linked.Count > 0, linked, scope.IsOrgWide, connection?.CheckedAt);
    }

    public async Task<Uri> ConnectAsync(HostScope scope, CancellationToken ct)
    {
        if (!scope.IsOrgWide) throw new DomainForbiddenException("marketing_social_org_only", "marketing_social_org_only");
        if (!publisher.IsConfigured) throw Invalid("marketing_social_unavailable");
        var connection = await db.MarketingSocialConnections.SingleOrDefaultAsync(c => c.OrgId == scope.OrgId, ct);
        if (connection is null)
        {
            // The title names the organization by its id only: the provider is a sub-processor and needs no name of the host.
            var profile = await publisher.CreateProfileAsync($"casazen-{scope.OrgId:N}", ct);
            connection = new MarketingSocialConnection
            {
                OrgId = scope.OrgId,
                Provider = publisher.Name,
                ProfileKey = profile.ProfileKey,
                ProviderRef = profile.ProviderRef,
                CreatedAt = clock.GetUtcNow().UtcDateTime,
            };
            db.MarketingSocialConnections.Add(connection);
            await db.SaveChangesAsync(ct);
        }

        connection.CheckedAt = null;
        await db.SaveChangesAsync(ct);
        return await publisher.LinkUrlAsync(connection.ProfileKey, ct);
    }

    // Publishing is the approval. Text and photos are frozen at the request, as the host saw them in the preview, and the content cannot
    // change until the post leaves or is cancelled.
    public async Task<SocialPostView> PublishAsync(HostScope scope, MarketingStudio studio, Guid assetId, PublishSocialRequest request, string? userId,
        CancellationToken ct)
    {
        if (!publisher.IsConfigured) throw Invalid("marketing_social_unavailable");
        var asset = await studio.Assets(scope).SingleOrDefaultAsync(a => a.Id == assetId, ct) ?? throw MarketingStudio.AssetNotFound();
        if (!MarketingChannels.IsSocial(asset.Channel)) throw Invalid("marketing_social_channel_required");
        if (await db.MarketingSocialPosts.AnyAsync(p => p.OrgId == scope.OrgId && p.AssetId == assetId &&
                (p.Status == SocialPostStatus.Scheduled || p.Status == SocialPostStatus.Publishing), ct))
            throw new DomainConflictException("marketing_asset_scheduled", "marketing_asset_scheduled");

        var status = await StatusAsync(scope, refresh: false, ct);
        var platforms = (request.Platforms is { Count: > 0 } chosen ? chosen : [asset.Channel])
            .Select(p => p.Trim().ToLowerInvariant()).Distinct().ToList();
        if (platforms.Any(p => !MarketingChannels.IsSocial(p))) throw Invalid("marketing_social_platform_invalid");
        if (platforms.Any(p => status.Accounts.All(a => a.Platform != p))) throw Invalid("marketing_social_not_linked");

        var creative = MarketingStudio.CreativeOf(asset);
        var caption = MarketingChannelRules.Caption(creative);
        if (string.IsNullOrWhiteSpace(caption) || platforms.Any(p => caption.Length > MarketingChannelRules.CaptionMax(p)))
            throw Invalid("marketing_body_too_long");
        if (platforms.Contains(MarketingChannels.Instagram) && creative.Media.Count == 0)
            throw Invalid("marketing_social_media_required");
        if (platforms.Any(p => creative.Media.Count > MarketingChannelRules.MediaMax(p)))
            throw Invalid("marketing_media_invalid");

        var now = clock.GetUtcNow().UtcDateTime;
        if (request.ScheduledAt is { } at && (at <= now.AddMinutes(1) || at > now.AddDays(180)))
            throw Invalid("invalid_schedule_time");

        var post = new MarketingSocialPost
        {
            OrgId = scope.OrgId,
            AssetId = asset.Id,
            PropertyId = asset.PropertyId,
            Platforms = string.Join(',', platforms),
            Status = request.ScheduledAt is null ? SocialPostStatus.Publishing : SocialPostStatus.Scheduled,
            Caption = caption,
            MediaUrlsJson = JsonSerializer.Serialize(creative.Media, Json),
            ScheduledAt = request.ScheduledAt,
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
            throw new DomainConflictException("marketing_asset_scheduled", "marketing_asset_scheduled");
        }

        try
        {
            if (request.ScheduledAt is { } when)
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
        return View(post);
    }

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

    // true = the provider could not be reached: the caller retries with the same idempotency key, so a retry never posts twice.
    public async Task<bool> RunAsync(Guid postId, CancellationToken ct)
    {
        var post = await db.MarketingSocialPosts.SingleOrDefaultAsync(p => p.Id == postId, ct);
        if (post is null || post.Status is not (SocialPostStatus.Scheduled or SocialPostStatus.Publishing)) return false;
        var now = clock.GetUtcNow().UtcDateTime;
        if (post.ScheduledAt is { } at && at > now.AddMinutes(1)) return false;

        if (!flags.IsEnabled(FeatureFlags.CrmMarketing) || !flags.IsEnabled(FeatureFlags.MarketingContentStudio) ||
            !flags.IsEnabled(FeatureFlags.MarketingSocialPublishing))
        {
            Fail(post, "marketing_social_disabled");
            await db.SaveChangesAsync(ct);
            return false;
        }

        var connection = await db.MarketingSocialConnections.SingleOrDefaultAsync(c => c.OrgId == post.OrgId, ct);
        if (connection is null || !publisher.IsConfigured)
        {
            Fail(post, "marketing_social_unavailable");
            await db.SaveChangesAsync(ct);
            return false;
        }

        post.Status = SocialPostStatus.Publishing;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogInformation("Social post {PostId} of org {OrgId} changed before publishing (cancelled): not published", post.Id, post.OrgId);
            return false;
        }

        var platforms = post.Platforms.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var media = JsonSerializer.Deserialize<List<string>>(post.MediaUrlsJson, Json) ?? [];
        var result = await publisher.PublishAsync(connection.ProfileKey,
            new SocialPublishRequest(post.Caption, platforms, media, post.Id.ToString("N")), ct);
        if (result.Transient)
        {
            logger.LogWarning("Social post {PostId} of org {OrgId}: provider unreachable, to be retried", post.Id, post.OrgId);
            return true;
        }

        post.ProviderPostId = result.ProviderPostId;
        post.ResultsJson = JsonSerializer.Serialize(result.Platforms, Json);
        var published = result.Platforms.Count(p => p.Success);
        post.Status = published == 0 ? SocialPostStatus.Failed
            : published < result.Platforms.Count ? SocialPostStatus.PartiallyPublished : SocialPostStatus.Published;
        post.PublishedAt = published > 0 ? clock.GetUtcNow().UtcDateTime : null;
        post.Error = published == result.Platforms.Count ? null : result.Platforms.First(p => !p.Success).Error;
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Social post {PostId} of org {OrgId}: {Status} ({Published}/{Total})", post.Id, post.OrgId, post.Status, published,
            result.Platforms.Count);
        return false;
    }

    public async Task GiveUpAsync(Guid postId, CancellationToken ct)
    {
        var post = await db.MarketingSocialPosts.SingleOrDefaultAsync(p => p.Id == postId, ct);
        if (post is null || post.Status != SocialPostStatus.Publishing) return;
        Fail(post, "marketing_social_provider_error");
        await db.SaveChangesAsync(ct);
    }

    private static void Fail(MarketingSocialPost post, string code)
    {
        post.Status = SocialPostStatus.Failed;
        post.Error = code;
    }

    private static SocialPostView View(MarketingSocialPost post) => new(
        post.Id,
        post.AssetId,
        post.Platforms.Split(',', StringSplitOptions.RemoveEmptyEntries),
        post.Status.ToString(),
        post.ScheduledAt,
        post.PublishedAt,
        JsonSerializer.Deserialize<List<SocialPlatformResult>>(post.ResultsJson, Json) ?? [],
        post.Error,
        post.CreatedAt);
}
