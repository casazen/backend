using System.Net;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Marketing;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Marketing;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public sealed record CampaignTimelineEntry(string Kind, DateTime At);

public sealed record CampaignDecision(string Kind, DateTime At, string? Reason);

public sealed record CampaignRevenue(string Currency, decimal Revenue, int Count);

public sealed record CampaignResults(int Bookings, IReadOnlyList<CampaignRevenue> RevenueByCurrency, bool ExternalDestination);

public sealed record CampaignDetail(
    Guid Id,
    Guid? PropertyId,
    string? PropertyName,
    Guid SegmentId,
    string? SegmentName,
    Guid? AssetId,
    string Subject,
    string Preheader,
    string? CoverUrl,
    CampaignStatus Status,
    bool IsAiGenerated,
    DateTime CreatedAt,
    DateTime? SubmittedAt,
    DateTime? ApprovedAt,
    string? ApprovedByName,
    DateTime? ScheduledAt,
    DateTime? SentAt,
    int SentCount,
    int ErrorCount,
    int UnsubscribeCount,
    string? LastError,
    Guid? PendingItemId,
    DateTime? ApprovalExpiresAt,
    CampaignDecision? LastDecision,
    AudienceReach? ReachNow,
    CampaignAudienceSnapshot? AudienceSnapshot,
    IReadOnlyList<string> AllowedActions,
    IReadOnlyList<CampaignTimelineEntry> Timeline,
    string? SubjectKind = null);

public sealed record CampaignPreview(string Subject, string Preheader, string Html, string FromName);

// What the campaign page shows and does. Every action checks the state on the server, so a stale page cannot send, delete or reschedule
// a campaign that has moved on; the buttons follow AllowedActions, computed by the same rules.
public sealed class CampaignViewerService(
    AppDbContext db,
    ICampaignService campaigns,
    MarketingStudio studio,
    IApprovalQueueService approvals,
    IBackgroundJobClient jobs,
    IEmailService email,
    TimeProvider clock,
    ILogger<CampaignViewerService> logger,
    IMarketingSegmentNames? segmentNames = null,
    IConfiguration? configuration = null)
{
    public const string TestSubjectPrefix = "[Prova] ";

    // A send due within this margin may already be running: it is neither moved nor cancelled.
    private static readonly TimeSpan SendingMargin = TimeSpan.FromMinutes(1);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<CampaignDetail> DetailAsync(HostScope scope, Guid id, CancellationToken ct)
    {
        var campaign = await FindAsync(scope, id, tracking: false, ct);
        var org = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == scope.OrgId, ct);
        var asset = await StudioAssetAsync(scope, id, ct);
        var creative = asset is null ? null : MarketingStudio.CreativeOf(asset);
        var propertyName = campaign.PropertyId is { } propertyId
            ? await db.Properties.AsNoTracking().Where(p => p.Id == propertyId && p.OrgId == scope.OrgId).Select(p => p.Name).SingleOrDefaultAsync(ct)
            : null;
        var items = await db.ApprovalQueueItems.AsNoTracking()
            .Where(i => i.OrgId == scope.OrgId && i.ItemType == ApprovalItemTypes.Campaign && i.ItemId == id)
            .OrderByDescending(i => i.CreatedAt)
            .Select(i => new { i.Id, i.Status, i.ExpiresAt, i.ApprovedAt, i.RejectionReason })
            .Take(5)
            .ToListAsync(ct);
        var pending = campaign.Status == CampaignStatus.PendingApproval ? items.FirstOrDefault(i => i.Status == ApprovalStatus.Pending) : null;
        var last = items.FirstOrDefault();
        var decision = campaign.Status == CampaignStatus.Draft && last is { Status: ApprovalStatus.Rejected or ApprovalStatus.Expired }
            ? new CampaignDecision(
                last.Status == ApprovalStatus.Rejected ? "rejected" : "expired",
                last.Status == ApprovalStatus.Rejected ? last.ApprovedAt ?? last.ExpiresAt : last.ExpiresAt,
                last.Status == ApprovalStatus.Rejected ? last.RejectionReason : null)
            : null;
        var hasDeliveries = await db.CampaignDeliveries.AnyAsync(d => d.OrgId == scope.OrgId && d.CampaignId == id, ct);
        var snapshot = SnapshotOf(campaign);

        return new CampaignDetail(
            campaign.Id,
            campaign.PropertyId,
            propertyName,
            campaign.SegmentId,
            campaign.Segment is { } segment
                ? MarketingSystemSegments.ReaderName(segment, segmentNames, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName)
                : null,
            asset?.Id,
            campaign.Subject,
            creative?.Preheader ?? string.Empty,
            creative?.Media.FirstOrDefault(),
            campaign.Status,
            campaign.IsAiGenerated,
            campaign.CreatedAt,
            campaign.SubmittedAt,
            campaign.ApprovedAt,
            await UserNameAsync(campaign.ApprovedBy, ct),
            campaign.ScheduledAt,
            campaign.SentAt,
            campaign.SentCount,
            campaign.ErrorCount,
            campaign.UnsubscribeCount,
            campaign.LastError,
            pending?.Id,
            pending?.ExpiresAt,
            decision,
            await ReachNowAsync(scope, campaign, ct),
            snapshot,
            CampaignActions.For(campaign.Status, hasDeliveries, pending is not null, CommercialModuleAccess.Allows(org, "crm", configuration)),
            Timeline(campaign, decision, snapshot),
            asset?.SubjectKind);
    }

    public async Task<CampaignPreview> PreviewAsync(HostScope scope, Guid id, CancellationToken ct)
    {
        var campaign = await FindAsync(scope, id, tracking: false, ct);
        var org = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == scope.OrgId, ct);
        var identity = CampaignSenderIdentity.Of(org);
        var asset = await StudioAssetAsync(scope, id, ct);
        var html = CampaignService.ComposeEmailBody(campaign.Body, campaign.Id, "#", identity.Sender,
            MarketingEmailFooter.CultureFor(null, org.DefaultLanguage));
        return new CampaignPreview(campaign.Subject, asset is null ? string.Empty : MarketingStudio.CreativeOf(asset).Preheader, html,
            identity.FromName ?? string.Empty);
    }

    public async Task<CampaignResults> ResultsAsync(HostScope scope, Guid id, CancellationToken ct)
    {
        await FindAsync(scope, id, tracking: false, ct);
        var assets = await db.MarketingAssets.AsNoTracking()
            .Where(a => a.OrgId == scope.OrgId && a.CampaignId == id && a.Destination != null)
            .Select(a => new { a.Id, a.PropertyId, a.ExternalDestination })
            .ToListAsync(ct);
        // A booking is the campaign's when it came through the link of one of its contents; a link to an external site brings no booking here.
        var attributed = assets.Where(a => !a.ExternalDestination).ToList();
        var keys = attributed.Select(a => a.Id.ToString("D")).ToList();
        var properties = attributed.Where(a => a.PropertyId != null).Select(a => a.PropertyId!.Value).Distinct().ToList();
        var anyProperty = attributed.Any(a => a.PropertyId == null);
        var revenue = keys.Count == 0
            ? []
            : await db.Bookings.AsNoTracking()
                .Where(b => b.OrgId == scope.OrgId && b.AttributionCampaign != null && keys.Contains(b.AttributionCampaign) &&
                    (anyProperty || properties.Contains(b.PropertyId)) &&
                    (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn || b.Status == BookingStatus.CheckedOut))
                .GroupBy(b => b.Property.Currency)
                .Select(g => new CampaignRevenue(g.Key, g.Sum(b => b.TotalPrice), g.Count()))
                .ToListAsync(ct);
        return new CampaignResults(revenue.Sum(r => r.Count), revenue, assets.Count > 0 && attributed.Count == 0);
    }

    public static CampaignAudienceSnapshot? SnapshotOf(Campaign campaign)
    {
        if (campaign.AudienceSnapshotJson is not { Length: > 0 } json) return null;
        try
        {
            return JsonSerializer.Deserialize<CampaignAudienceSnapshot>(json, CampaignService.SnapshotJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<Guid> UpdateTextAsync(HostScope scope, Guid id, string subject, string text, string userId, CancellationToken ct)
    {
        var campaign = await FindAsync(scope, id, tracking: true, ct);
        if (campaign.Status != CampaignStatus.Draft)
            throw new DomainConflictException("marketing_asset_locked", "marketing_asset_locked");
        return await studio.AdoptCampaignAsync(scope, campaign, subject, text, userId, ct);
    }

    public async Task DeleteAsync(HostScope scope, Guid id, CancellationToken ct)
    {
        var campaign = await FindAsync(scope, id, tracking: true, ct);
        var hasDeliveries = await db.CampaignDeliveries.AnyAsync(d => d.OrgId == scope.OrgId && d.CampaignId == id, ct);
        if (!CampaignActions.Allows(campaign.Status, CampaignActions.Delete, hasDeliveries))
            throw new DomainConflictException("campaign_not_deletable", "campaign_not_deletable");
        // The contents stay in the library: a campaign deleted by mistake can be made again from them.
        var assets = await db.MarketingAssets.Where(a => a.OrgId == scope.OrgId && a.CampaignId == id).ToListAsync(ct);
        foreach (var asset in assets) asset.CampaignId = null;
        db.Campaigns.Remove(campaign);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Campaign {CampaignId} of org {OrgId} deleted in status {Status}", id, scope.OrgId, campaign.Status);
    }

    public async Task<Guid> DuplicateAsync(HostScope scope, Guid id, string userId, CancellationToken ct)
    {
        var campaign = await FindAsync(scope, id, tracking: false, ct);
        if (campaign.PropertyId is null) MarketingScope.RequireOrgWide(scope);
        return await studio.DuplicateCampaignAsync(scope, campaign, userId, ct);
    }

    public async Task WithdrawAsync(HostScope scope, Guid id, string userId, string reason, CancellationToken ct)
    {
        var campaign = await FindAsync(scope, id, tracking: false, ct);
        if (campaign.Status != CampaignStatus.PendingApproval)
            throw new DomainConflictException("campaign_not_pending_approval", "campaign_not_pending_approval");
        if (await PendingItemAsync(scope, id, ct) is { } itemId)
            await approvals.RejectAsync(scope, itemId, userId, reason, ct);
        else
            await campaigns.ReturnToDraftAsync(id, scope.OrgId, ct);
    }

    public async Task ApproveAsync(HostScope scope, Guid id, string userId, CancellationToken ct)
    {
        var campaign = await FindAsync(scope, id, tracking: false, ct);
        var org = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == scope.OrgId, ct);
        // The same rule as the approval queue: who decides a campaign needs the CRM add-on of the org besides the marketing permission.
        if (!CommercialModuleAccess.Allows(org, "crm", configuration))
            throw new DomainForbiddenException("campaign_approval_forbidden", "campaign_approval_forbidden");
        if (campaign.Status != CampaignStatus.PendingApproval || await PendingItemAsync(scope, id, ct) is not { } itemId)
            throw new DomainConflictException("campaign_not_pending_approval", "campaign_not_pending_approval");
        await approvals.ApproveAsync(scope, itemId, userId, ct);
    }

    public async Task ReturnToDraftAsync(HostScope scope, Guid id, CancellationToken ct)
    {
        var campaign = await FindAsync(scope, id, tracking: false, ct);
        if (campaign.Status != CampaignStatus.Approved)
            throw new DomainConflictException("campaign_not_approved", "campaign_not_approved");
        await campaigns.ReturnToDraftAsync(id, scope.OrgId, ct);
    }

    public async Task UnscheduleAsync(HostScope scope, Guid id, CancellationToken ct)
    {
        var campaign = await FindAsync(scope, id, tracking: true, ct);
        RequireMovableSchedule(campaign);
        campaign.Status = CampaignStatus.Approved;
        campaign.ScheduledAt = null;
        campaign.ScheduleVersion++;
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Campaign {CampaignId} of org {OrgId} unscheduled", id, scope.OrgId);
    }

    public async Task ScheduleAsync(HostScope scope, Guid id, DateTime at, CancellationToken ct)
    {
        var campaign = await FindAsync(scope, id, tracking: true, ct);
        var utc = at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc);
        if (utc <= Now) throw new DomainRuleException("invalid_schedule_time", "invalid_schedule_time");
        if (campaign.Status == CampaignStatus.Scheduled)
            RequireMovableSchedule(campaign);
        else if (campaign.Status is not (CampaignStatus.Approved or CampaignStatus.Failed))
            throw new DomainConflictException("campaign_not_approved", "campaign_not_approved");
        await ScheduleAtAsync(campaign, utc, ct);
    }

    public async Task SendNowAsync(HostScope scope, Guid id, CancellationToken ct)
    {
        var campaign = await FindAsync(scope, id, tracking: true, ct);
        if (campaign.Status is not (CampaignStatus.Approved or CampaignStatus.Failed))
            throw new DomainConflictException("campaign_not_approved", "campaign_not_approved");
        await ScheduleAtAsync(campaign, Now, ct);
    }

    // To the caller's own verified address only, and with no delivery row: a test is never a send to a guest, never counts towards the
    // monthly limit and never shows in the results. Its link goes straight to the destination, so it is not counted as a visit.
    public async Task SendTestAsync(HostScope scope, Guid id, string to, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(to);
        var campaign = await FindAsync(scope, id, tracking: false, ct);
        var org = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == scope.OrgId, ct);
        var identity = CampaignSenderIdentity.Of(org);
        var body = campaign.Body;
        var assets = await db.MarketingAssets.AsNoTracking()
            .Where(a => a.OrgId == scope.OrgId && a.CampaignId == id && a.Destination != null)
            .Select(a => new { a.Id, a.Destination })
            .ToListAsync(ct);
        foreach (var asset in assets)
            body = WithoutVisitCounter(body, asset.Id, asset.Destination!);
        var html = CampaignService.ComposeEmailBody(body, campaign.Id, "#", identity.Sender, MarketingEmailFooter.CultureFor(null, org.DefaultLanguage));
        var result = await email.SendEmailAsync(to, TestSubjectPrefix + campaign.Subject, html, identity.ReplyTo, identity.FromName);
        if (!result.Success)
        {
            logger.LogWarning("Test of campaign {CampaignId} of org {OrgId} not sent: skipped={Skipped}, transient={Transient}",
                id, scope.OrgId, result.Skipped, result.IsTransient);
            throw new DomainRuleException("campaign_test_failed", "campaign_test_failed");
        }

        logger.LogInformation("Test of campaign {CampaignId} of org {OrgId} sent to the caller", id, scope.OrgId);
    }

    private static string WithoutVisitCounter(string html, Guid assetId, string destination) =>
        Regex.Replace(html, $@"https?://[^""'\s<>]*/api/marketing/visit/{assetId:D}", WebUtility.HtmlEncode(destination).Replace("$", "$$"),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private async Task ScheduleAtAsync(Campaign campaign, DateTime at, CancellationToken ct)
    {
        var (status, scheduledAt, lastError) = (campaign.Status, campaign.ScheduledAt, campaign.LastError);
        campaign.Status = CampaignStatus.Scheduled;
        campaign.ScheduledAt = at;
        campaign.LastError = null;
        campaign.ScheduleVersion++;
        await db.SaveChangesAsync(ct);
        try
        {
            CampaignSendJob.Schedule(jobs, campaign, at);
        }
        catch
        {
            (campaign.Status, campaign.ScheduledAt, campaign.LastError) = (status, scheduledAt, lastError);
            campaign.ScheduleVersion++;
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        logger.LogInformation("Campaign {CampaignId} of org {OrgId} scheduled at {ScheduledAt} (version {Version})",
            campaign.Id, campaign.OrgId, at, campaign.ScheduleVersion);
    }

    private void RequireMovableSchedule(Campaign campaign)
    {
        if (campaign.Status != CampaignStatus.Scheduled)
            throw new DomainConflictException("campaign_not_scheduled", "campaign_not_scheduled");
        if (campaign.ScheduledAt is { } at && at <= Now + SendingMargin)
            throw new DomainConflictException("campaign_sending", "campaign_sending");
    }

    internal IQueryable<Campaign> Accessible(HostScope scope)
    {
        var all = db.Campaigns.Where(c => c.OrgId == scope.OrgId);
        if (scope.IsOrgWide) return all;
        var properties = db.Properties.Where(p => p.OrgId == scope.OrgId).InScope(scope);
        return all.Where(c => c.PropertyId.HasValue && properties.Any(p => p.Id == c.PropertyId));
    }

    private async Task<Campaign> FindAsync(HostScope scope, Guid id, bool tracking, CancellationToken ct)
    {
        var query = Accessible(scope).Include(c => c.Segment);
        return await (tracking ? query : query.AsNoTracking()).SingleOrDefaultAsync(c => c.Id == id, ct)
            ?? throw new NotFoundException("campaign not found") { Code = "campaign_not_found", MessageKey = "campaign_not_found" };
    }

    private Task<MarketingAsset?> StudioAssetAsync(HostScope scope, Guid campaignId, CancellationToken ct) =>
        studio.Assets(scope).AsNoTracking()
            .Where(a => a.CampaignId == campaignId && a.ContentJson != null)
            .OrderBy(a => a.CreatedAt)
            .FirstOrDefaultAsync(ct);

    private Task<Guid?> PendingItemAsync(HostScope scope, Guid campaignId, CancellationToken ct) =>
        db.ApprovalQueueItems.AsNoTracking()
            .Where(i => i.OrgId == scope.OrgId && i.ItemType == ApprovalItemTypes.Campaign && i.ItemId == campaignId && i.Status == ApprovalStatus.Pending)
            .Select(i => (Guid?)i.Id)
            .FirstOrDefaultAsync(ct);

    private async Task<string?> UserNameAsync(string? userId, CancellationToken ct)
    {
        if (userId is not { Length: > 0 }) return null;
        var user = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.FirstName, u.LastName }).SingleOrDefaultAsync(ct);
        var name = user is null ? string.Empty : $"{user.FirstName} {user.LastName}".Trim();
        return name.Length > 0 ? name : null;
    }

    // The reach of today, next to the snapshot of the send: only for a campaign that has not left yet or can leave again.
    private async Task<AudienceReach?> ReachNowAsync(HostScope scope, Campaign campaign, CancellationToken ct)
    {
        if (campaign.Status is CampaignStatus.Sending or CampaignStatus.Sent) return null;
        try
        {
            return await campaigns.PreviewReachAsync(campaign.SegmentId, scope, campaign.PropertyId, ct);
        }
        catch (Exception ex) when (ex is DomainException or NotFoundException)
        {
            logger.LogInformation("Reach of campaign {CampaignId} not available: {Error}", campaign.Id, ex.GetType().Name);
            return null;
        }
    }

    private static List<CampaignTimelineEntry> Timeline(Campaign campaign, CampaignDecision? decision, CampaignAudienceSnapshot? snapshot)
    {
        var entries = new List<CampaignTimelineEntry> { new("created", campaign.CreatedAt) };
        if (campaign.SubmittedAt is { } submitted) entries.Add(new("submitted", submitted));
        if (decision is not null) entries.Add(new(decision.Kind, decision.At));
        if (campaign.ApprovedAt is { } approved) entries.Add(new("approved", approved));
        if (campaign.Status is CampaignStatus.Scheduled or CampaignStatus.Sending && campaign.ScheduledAt is { } scheduled)
            entries.Add(new("scheduled", scheduled));
        if (campaign.SentAt is { } sent) entries.Add(new("sent", sent));
        if (campaign.Status == CampaignStatus.Failed) entries.Add(new("failed", snapshot?.At ?? campaign.ScheduledAt ?? campaign.CreatedAt));
        return entries.OrderBy(e => e.At).ToList();
    }
}
