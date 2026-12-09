using System.Globalization;
using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email.Templates;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public record SocialPostQuery(IReadOnlyList<string>? Status = null, string? Platform = null, DateTime? From = null, DateTime? To = null,
    string? Before = null, int? Take = null);

// When: the day the post belongs to on the calendar (published, else planned, else requested).
public record SocialPostItem(Guid Id, Guid AssetId, IReadOnlyList<string> Platforms, string Status, DateTime? ScheduledAt, DateTime? PublishedAt,
    IReadOnlyList<SocialPlatformResult> Results, string? Error, DateTime CreatedAt, string? Link, DateTime When, string Subject, string Channel,
    Guid? PropertyId, string CaptionExcerpt, string? MediaUrl, bool CanCancel, bool CanRetry, bool CanReschedule);

public record SocialPostPage(IReadOnlyList<SocialPostItem> Items, string? Next);

public record RetrySocialRequest(string? ReturnPath = null);

public record RescheduleSocialRequest(DateTime? ScheduledAt);

public record LatestSocialPost(Guid Id, string Status, DateTime? ScheduledAt, DateTime? PublishedAt, string? Error);

public sealed partial class MarketingSocialService
{
    public const int PostPageMax = 100;
    private const int PostPageDefault = 50;
    private const int CaptionExcerptMax = 200;

    // The job of a post fires at its old time too: a change that close to it could meet the job already running, so it is refused instead.
    private static readonly TimeSpan RescheduleLead = TimeSpan.FromMinutes(2);

    private static NotFoundException PostNotFound() =>
        new("social post not found") { Code = "marketing_social_post_not_found", MessageKey = "marketing_social_post_not_found" };

    private IQueryable<MarketingSocialPost> VisiblePosts(HostScope scope, MarketingStudio studio)
    {
        var assets = studio.Assets(scope).Select(a => a.Id);
        return db.MarketingSocialPosts.Where(p => p.OrgId == scope.OrgId && assets.Contains(p.AssetId));
    }

    public async Task<SocialPostPage> ListPostsAsync(HostScope scope, MarketingStudio studio, SocialPostQuery query, CancellationToken ct)
    {
        var statuses = new List<SocialPostStatus>();
        foreach (var value in query.Status ?? [])
        {
            if (!Enum.TryParse<SocialPostStatus>(value, ignoreCase: true, out var status) || !Enum.IsDefined(status) ||
                int.TryParse(value, out _))
                throw Invalid("marketing_social_filter_invalid");
            statuses.Add(status);
        }

        var platform = query.Platform?.Trim().ToLowerInvariant();
        if (platform is { Length: > 0 } && !MarketingChannels.IsSocial(platform)) throw Invalid("marketing_social_filter_invalid");
        if (query.From is { } from && query.To is { } to && from > to) throw Invalid("marketing_social_filter_invalid");
        var take = Math.Clamp(query.Take ?? PostPageDefault, 1, PostPageMax);
        var cursor = query.Before is { Length: > 0 } before ? Cursor.Parse(before) ?? throw Invalid("marketing_social_filter_invalid") : null;

        var assets = studio.Assets(scope);
        var rows = from p in db.MarketingSocialPosts.AsNoTracking()
                   join a in assets on p.AssetId equals a.Id
                   where p.OrgId == scope.OrgId
                   select new
                   {
                       Post = p,
                       When = p.PublishedAt ?? p.ScheduledAt ?? p.CreatedAt,
                       a.Subject,
                       a.Channel,
                       Superseded = db.MarketingSocialPosts.Any(q => q.OrgId == p.OrgId && q.AssetId == p.AssetId && q.CreatedAt > p.CreatedAt &&
                           q.Status != SocialPostStatus.Cancelled),
                   };
        if (statuses.Count > 0) rows = rows.Where(r => statuses.Contains(r.Post.Status));
        if (platform is { Length: > 0 })
        {
            var token = "," + platform + ",";
            rows = rows.Where(r => ("," + r.Post.Platforms + ",").Contains(token));
        }

        if (query.From is { } start)
        {
            var utc = Utc(start);
            rows = rows.Where(r => r.When >= utc);
        }

        if (query.To is { } end)
        {
            var utc = Utc(end);
            rows = rows.Where(r => r.When < utc);
        }

        if (cursor is { } c)
            rows = rows.Where(r => r.When < c.When || (r.When == c.When && r.Post.CreatedAt < c.CreatedAt));

        var page = await rows.OrderByDescending(r => r.When).ThenByDescending(r => r.Post.CreatedAt).Take(take + 1).ToListAsync(ct);
        var now = Now;
        var items = page.Take(take).Select(r =>
        {
            var view = View(r.Post);
            var photos = JsonSerializer.Deserialize<List<string>>(r.Post.MediaUrlsJson, Json) ?? [];
            var excerpt = r.Post.Caption.Length <= CaptionExcerptMax ? r.Post.Caption : r.Post.Caption[..CaptionExcerptMax].TrimEnd() + "…";
            return new SocialPostItem(view.Id, view.AssetId, view.Platforms, view.Status, view.ScheduledAt, view.PublishedAt, view.Results, view.Error,
                view.CreatedAt, view.Link, r.When, r.Subject, r.Channel, r.Post.PropertyId, excerpt, photos.FirstOrDefault(),
                CanCancel: r.Post.Status == SocialPostStatus.Scheduled,
                CanRetry: Retryable(r.Post) && !r.Superseded,
                CanReschedule: Reschedulable(r.Post, now));
        }).ToList();
        var next = page.Count > take ? new Cursor(page[take - 1].When, page[take - 1].Post.CreatedAt).ToString() : null;
        return new SocialPostPage(items, next);
    }

    private static bool Retryable(MarketingSocialPost post) =>
        post.Status is SocialPostStatus.Failed or SocialPostStatus.PartiallyPublished && FailedPlatforms(post).Count > 0;

    private static bool Reschedulable(MarketingSocialPost post, DateTime now) =>
        post.Status == SocialPostStatus.Scheduled && post.ScheduledAt is { } at && at > now + RescheduleLead;

    private static List<string> FailedPlatforms(MarketingSocialPost post)
    {
        var published = ResultsOf(post).Where(r => r.Success).Select(r => r.Platform).ToHashSet(StringComparer.Ordinal);
        return post.Platforms.Split(',', StringSplitOptions.RemoveEmptyEntries).Where(p => !published.Contains(p)).ToList();
    }

    // A new post for the networks that did not publish, through the same «Pubblica» as the first time: the same checks, a new idempotency
    // key, and the Facebook login first when the connection is no longer valid. Only the last post of a content is retried, so a retry that
    // already went out is never sent again from the old one.
    public async Task<SocialPublishResponse> RetryAsync(HostScope scope, MarketingStudio studio, Guid postId, RetrySocialRequest request,
        string? userId, CancellationToken ct)
    {
        var post = await VisiblePosts(scope, studio).AsNoTracking().SingleOrDefaultAsync(p => p.Id == postId, ct) ?? throw PostNotFound();
        if (!Retryable(post) || await db.MarketingSocialPosts.AnyAsync(q => q.OrgId == post.OrgId && q.AssetId == post.AssetId &&
                q.CreatedAt > post.CreatedAt && q.Status != SocialPostStatus.Cancelled, ct))
            throw new DomainConflictException("marketing_social_not_retryable", "marketing_social_not_retryable");

        var platforms = FailedPlatforms(post);
        logger.LogInformation("Social post {PostId} of org {OrgId}: retry asked for {Platforms}", post.Id, scope.OrgId, string.Join(',', platforms));
        return await PublishAsync(scope, studio, post.AssetId, new PublishSocialRequest(platforms, null, request.ReturnPath), userId, ct);
    }

    // The status is the concurrency token of the row: a cancellation or the job that starts publishing wins over a change of time made at the
    // same moment, and the change is then refused.
    public async Task<SocialPostView> RescheduleAsync(HostScope scope, MarketingStudio studio, Guid postId, RescheduleSocialRequest request,
        CancellationToken ct)
    {
        if (request.ScheduledAt is not { } requested) throw Invalid("invalid_schedule_time");
        var at = Utc(requested);
        var now = Now;
        if (at <= now.AddMinutes(1) || at > now.AddDays(180)) throw Invalid("invalid_schedule_time");

        var post = await VisiblePosts(scope, studio).SingleOrDefaultAsync(p => p.Id == postId, ct) ?? throw PostNotFound();
        if (!Reschedulable(post, now))
            throw new DomainConflictException("marketing_social_not_reschedulable", "marketing_social_not_reschedulable");

        var previous = post.ScheduledAt;
        post.ScheduledAt = at;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(post).State = EntityState.Detached;
            throw new DomainConflictException("marketing_social_not_reschedulable", "marketing_social_not_reschedulable");
        }

        // The job of the old time stays queued and does nothing: RunAsync leaves a post whose time is still ahead.
        jobs.Schedule<Jobs.SocialPostPublishJob>(j => j.PublishAsync(post.OrgId, post.Id, 0, CancellationToken.None), at);
        logger.LogInformation("Social post {PostId} of org {OrgId} moved from {Previous:o} to {Next:o}", post.Id, scope.OrgId, previous, at);
        return View(post);
    }

    public static async Task<Dictionary<Guid, LatestSocialPost>> LatestPostsAsync(AppDbContext db, Guid orgId, IReadOnlyCollection<Guid> assetIds,
        CancellationToken ct)
    {
        if (assetIds.Count == 0) return [];
        var rows = await db.MarketingSocialPosts.AsNoTracking()
            .Where(p => p.OrgId == orgId && assetIds.Contains(p.AssetId) &&
                !db.MarketingSocialPosts.Any(q => q.OrgId == orgId && q.AssetId == p.AssetId && q.CreatedAt > p.CreatedAt))
            .Select(p => new { p.AssetId, p.Id, p.Status, p.ScheduledAt, p.PublishedAt, p.Error })
            .ToListAsync(ct);
        return rows.GroupBy(r => r.AssetId).ToDictionary(g => g.Key, g =>
        {
            var r = g.First();
            return new LatestSocialPost(r.Id, r.Status.ToString(), r.ScheduledAt, r.PublishedAt, r.Error);
        });
    }

    // The person who asked for the post is the one waiting for it: told on the phone, best effort, like a campaign that did not leave. The
    // social page lists the failure in any case.
    private async Task NotifyIfFailedAsync(MarketingSocialPost post, CancellationToken ct)
    {
        if (push is null || notificationPreferences is not INotificationPreferenceService preferences || post.CreatedBy is not { Length: > 0 } userId ||
            post.Status is not (SocialPostStatus.Failed or SocialPostStatus.PartiallyPublished) ||
            !flags.IsEnabled(FeatureFlags.MarketingSocialHub))
            return;
        try
        {
            var recipients = await preferences.ResolveAsync(new NotificationEventContext(
                post.OrgId,
                NotificationEventType.AiDraftToApprove,
                post.PropertyId,
                RequiredPermission: new NotificationPermission(OrgRoleCatalog.ShortRent, HostPermissions.Marketing),
                OnlyUserId: userId), ct);
            if (!recipients.Any(r => r.UserId == userId && r.NowChannels.HasFlag(NotificationChannels.MobilePush))) return;
            var subject = await db.MarketingAssets.AsNoTracking().Where(a => a.Id == post.AssetId && a.OrgId == post.OrgId)
                .Select(a => a.Subject).SingleOrDefaultAsync(ct) ?? string.Empty;
            var text = EmailTemplates.SocialPostFailedPush(EmailTemplates.DefaultCulture, subject, post.Status == SocialPostStatus.PartiallyPublished);
            push.Enqueue($"social-post-failed:{post.Id:N}", PushAudience.User(post.OrgId, userId),
                new PushNotificationPayload(text.Title, text.Body, PushTypes.SocialPostFailed, null, PushRoutes.Approvals()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The push about the social post {PostId} that did not publish could not be queued", post.Id);
        }
    }

    // A time without an offset is read as UTC: the web app always sends the instant, converted from the Rome wall clock.
    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    private sealed record Cursor(DateTime When, DateTime CreatedAt)
    {
        public override string ToString() =>
            string.Create(CultureInfo.InvariantCulture, $"{When.Ticks}.{CreatedAt.Ticks}");

        public static Cursor? Parse(string value)
        {
            var parts = value.Split('.');
            return parts.Length == 2 &&
                   long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var when) &&
                   long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var created) &&
                   when is >= 0 and <= 3155378975999999999 && created is >= 0 and <= 3155378975999999999
                ? new Cursor(new DateTime(when, DateTimeKind.Utc), new DateTime(created, DateTimeKind.Utc))
                : null;
        }
    }
}
