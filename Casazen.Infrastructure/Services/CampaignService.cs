using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Models;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Marketing;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Text.Json;

namespace Casazen.Infrastructure.Services;

public class CampaignService(
    AppDbContext db,
    IConditionEvaluator conditionEvaluator,
    ISuppressionService suppressionService,
    Infrastructure.External.IEmailService emailService,
    MarketingUnsubscribeLinks unsubscribeLinks,
    IBackgroundJobClient backgroundJobClient,
    IFeatureFlags featureFlags,
    TimeProvider timeProvider,
    ILogger<CampaignService> logger,
    IApprovalQueueService? approvalQueue = null,
    IConfiguration? configuration = null,
    IMarketingAudienceBreakdown? audienceBreakdown = null,
    IPushNotificationService? push = null,
    INotificationPreferenceService? notificationPreferences = null) : ICampaignService
{
    public async Task<Campaign> CreateDraftAsync(
        Guid orgId,
        Guid segmentId,
        string subject,
        string body,
        bool isAiGenerated,
        CancellationToken cancellationToken = default, Guid? propertyId = null)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(body);

        var segment = await db.GuestSegments
            .Where(s => s.Id == segmentId && s.OrgId == orgId)
            .FirstOrDefaultAsync(cancellationToken);

        if (segment is null)
            throw new DomainRuleException("segment_not_found", $"Segment {segmentId} not found for org {orgId}");

        var campaign = new Campaign
        {
            OrgId = orgId,
            SegmentId = segmentId,
            PropertyId = propertyId,
            Subject = subject,
            Body = body,
            IsAiGenerated = isAiGenerated,
            Status = CampaignStatus.Draft,
            CreatedAt = timeProvider.GetUtcNow().UtcDateTime
        };

        db.Campaigns.Add(campaign);
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Campaign draft created: id={CampaignId}, segmentId={SegmentId}, orgId={OrgId}, aiGenerated={IsAi}",
            campaign.Id, segmentId, orgId, isAiGenerated);

        return campaign;
    }

    public async Task SubmitForApprovalAsync(Guid campaignId, Guid orgId, CancellationToken cancellationToken = default)
    {
        var campaign = await db.Campaigns
            .Where(c => c.Id == campaignId && c.OrgId == orgId)
            .FirstOrDefaultAsync(cancellationToken);

        if (campaign is null)
            throw new DomainRuleException("campaign_not_found", $"Campaign {campaignId} not found");

        if (campaign.Status != CampaignStatus.Draft)
            throw new DomainRuleException("campaign_not_draft", "Only draft campaigns can be submitted for approval");

        // The approval queue creates the item: it alerts the people who may decide and raises the "To do", and
        // approving the item runs the campaign's own action (CampaignApprovalAction). The new status of the campaign is saved by the same statement
        // that saves the item (one context), so the two never part.
        var queue = approvalQueue ?? throw new InvalidOperationException("The approval queue is not registered (AddApprovalQueueActions).");
        campaign.Status = CampaignStatus.PendingApproval;
        campaign.SubmittedAt = timeProvider.GetUtcNow().UtcDateTime;

        var queueItem = await queue.SubmitForApprovalAsync(
            orgId,
            ApprovalItemTypes.Campaign,
            campaignId,
            ApprovalQueueRules.CampaignTextOf(campaign.Subject, campaign.Body),
            campaign.IsAiGenerated,
            propertyId: campaign.PropertyId,
            originAction: ApprovalOriginActions.ApproveCampaign,
            cancellationToken: cancellationToken);

        logger.LogInformation(
            "Campaign submitted for approval: campaignId={CampaignId}, queueId={QueueId}",
            campaignId, queueItem.Id);
    }

    public async Task ScheduleAsync(Guid campaignId, DateTime scheduledAt, Guid orgId, CancellationToken cancellationToken = default)
    {
        var campaign = await db.Campaigns
            .Where(c => c.Id == campaignId && c.OrgId == orgId)
            .FirstOrDefaultAsync(cancellationToken);

        if (campaign is null)
            throw new DomainRuleException("campaign_not_found", $"Campaign {campaignId} not found");

        if (campaign.Status == CampaignStatus.Scheduled && campaign.ScheduledAt == scheduledAt) return;
        if (campaign.Status != CampaignStatus.Approved)
            throw new DomainRuleException("campaign_not_approved", "Only approved campaigns can be scheduled");

        if (scheduledAt <= timeProvider.GetUtcNow().UtcDateTime)
            throw new DomainRuleException("invalid_schedule_time", "Scheduled time must be in the future");

        campaign.ScheduledAt = scheduledAt;
        campaign.Status = CampaignStatus.Scheduled;
        campaign.ScheduleVersion++;

        await db.SaveChangesAsync(cancellationToken);

        try
        {
            Jobs.CampaignSendJob.Schedule(backgroundJobClient, campaign, scheduledAt);
        }
        catch
        {
            campaign.Status = CampaignStatus.Approved;
            campaign.ScheduledAt = null;
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        logger.LogInformation(
            "Campaign scheduled: campaignId={CampaignId}, scheduledAt={ScheduledAt}",
            campaignId, scheduledAt);
    }

    public async Task<Campaign> MarkApprovedAsync(
        Guid campaignId,
        Guid orgId,
        string? subject,
        string? body,
        CancellationToken cancellationToken = default,
        string? approvedBy = null)
    {
        if ((subject is null) != (body is null))
            throw new ArgumentException("The edited subject and the edited body come together: both, or neither.", nameof(subject));

        var campaign = await db.Campaigns
            .Where(c => c.Id == campaignId && c.OrgId == orgId)
            .FirstOrDefaultAsync(cancellationToken);

        if (campaign is null)
            throw new DomainRuleException("campaign_not_found", $"Campaign {campaignId} not found");

        // A retry after a scheduling that failed (or after the item could not be saved) finds the work done. What the host approved last is the text that goes out, so an edit of this
        // call is applied (to a scheduled campaign too: the send job reads the campaign when it runs); with no edit the campaign is returned as it is.
        if (campaign.Status is CampaignStatus.Approved or CampaignStatus.Scheduled)
        {
            if (subject is not null && body is not null
                && (!string.Equals(campaign.Subject, subject, StringComparison.Ordinal) || !string.Equals(campaign.Body, body, StringComparison.Ordinal)))
            {
                CheckEditedText(subject, body);
                campaign.Subject = subject;
                campaign.Body = body;
                await db.SaveChangesAsync(cancellationToken);
            }

            return campaign;
        }

        if (campaign.Status != CampaignStatus.PendingApproval)
            throw new DomainConflictException("campaign_not_pending_approval", "Only campaigns waiting for approval can be approved");

        var edited = subject is not null && body is not null
            && (!string.Equals(campaign.Subject, subject, StringComparison.Ordinal) || !string.Equals(campaign.Body, body, StringComparison.Ordinal));
        if (subject is not null && body is not null)
        {
            CheckEditedText(subject, body);

            campaign.Subject = subject;
            campaign.Body = body;
        }

        if (campaign.ScheduledAt is { } scheduledAt && scheduledAt <= timeProvider.GetUtcNow().UtcDateTime)
            campaign.ScheduledAt = null;

        campaign.Status = CampaignStatus.Approved;
        campaign.ApprovedAt = timeProvider.GetUtcNow().UtcDateTime;
        campaign.ApprovedBy = approvedBy is { Length: > 0 and <= 128 } ? approvedBy : null;
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Campaign approved: campaignId={CampaignId}, orgId={OrgId}, edited={Edited}, hasTime={HasTime}",
            campaignId, orgId, edited, campaign.ScheduledAt is not null);

        return campaign;
    }

    private static void CheckEditedText(string subject, string body)
    {
        if (subject.Length is 0 or > ApprovalQueueRules.CampaignSubjectMaxLength || string.IsNullOrWhiteSpace(body))
            throw new ArgumentException("The edited subject is one line of at most 200 characters and the body is not empty.", nameof(subject));
    }

    public async Task ReturnToDraftAsync(Guid campaignId, Guid orgId, CancellationToken cancellationToken = default)
    {
        var campaign = await db.Campaigns
            .Where(c => c.Id == campaignId && c.OrgId == orgId)
            .FirstOrDefaultAsync(cancellationToken);

        if (campaign is null || campaign.Status is not (CampaignStatus.PendingApproval or CampaignStatus.Approved or CampaignStatus.Scheduled))
        {
            logger.LogInformation(
                "Campaign {CampaignId} of org {OrgId} was not waiting for approval: nothing to return to a draft",
                campaignId, orgId);
            return;
        }

        if (campaign.Status is CampaignStatus.Approved or CampaignStatus.Scheduled)
            campaign.ScheduledAt = null;

        campaign.Status = CampaignStatus.Draft;
        campaign.ScheduleVersion++;
        campaign.ApprovedAt = null;
        campaign.ApprovedBy = null;
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Campaign returned to a draft after a rejection: campaignId={CampaignId}", campaignId);
    }

    public Task<List<string>> GetRecipientsAsync(
        Guid segmentId,
        Guid orgId,
        HostScope scope,
        CancellationToken cancellationToken = default)
        => EligibleEmailsAsync(segmentId, orgId, scope, null, cancellationToken);

    private async Task<List<string>> EligibleEmailsAsync(Guid segmentId, Guid orgId, HostScope scope, Guid? propertyId, CancellationToken cancellationToken) =>
        (await ResolveAudienceAsync(segmentId, orgId, scope, propertyId, applyMonthlyCap: true, cancellationToken)).Select(r => r.Value).ToList();

    private CrmReachability Reachability => CrmReachability.For(featureFlags);

    private IQueryable<GuestContact> CampaignEmailContacts() =>
        db.GuestContacts.AsNoTracking().Where(Reachability.MarketableEmail);

    private static void CheckScope(Guid orgId, HostScope scope)
    {
        if (scope.OrgId != orgId)
            throw new DomainRuleException("invalid_scope", "marketing_invalid_scope");
    }

    // The send applies the monthly limit itself, delivery by delivery (ReserveAsync), where it is safe against a concurrent send.
    private async Task<List<GuestContact>> ResolveAudienceAsync(Guid segmentId, Guid orgId, HostScope scope,
        Guid? propertyId, bool applyMonthlyCap, CancellationToken ct)
    {
        CheckScope(orgId, scope);
        var condition = await SegmentConditionAsync(segmentId, orgId, scope, ct);
        if (!MarketingSegmentRules.IsValid(condition, conditionEvaluator)) return [];
        return await new MarketingAudienceQuery(db, timeProvider, Reachability).RecipientsAsync(condition, scope, propertyId, applyMonthlyCap, ct);
    }

    private async Task<Condition> SegmentConditionAsync(Guid segmentId, Guid orgId, HostScope scope, CancellationToken ct)
    {
        var segment = (scope.IsOrgWide
                ? await db.GuestSegments.AsNoTracking().SingleOrDefaultAsync(s => s.Id == segmentId && s.OrgId == orgId, ct)
                : await GuestSegmentScope.FindAsync(db, scope, segmentId, ct))
            ?? throw new DomainRuleException("segment_not_found", "segment_not_found");
        return JsonSerializer.Deserialize<Condition>(segment.ConditionJson) ??
            throw new DomainRuleException("invalid_condition_json", "marketing_invalid_condition");
    }

    /// <summary>
    /// Reserves the delivery of <paramref name="campaign"/> to the person of <paramref name="contact"/>, within the monthly limit. The person is
    /// the merge family of the profile: what was sent to a profile since merged into it counts, and a campaign one of them already received is
    /// not sent again. New deliveries go to the living profile only, so the unique slot of the month keeps two concurrent sends within the limit.
    /// </summary>
    private async Task<CampaignDelivery?> ReserveAsync(Campaign campaign, GuestContact contact, int limit, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        int month = now.Year * 100 + now.Month;
        var profileId = contact.GuestCrmProfileId!.Value;
        var history = db.CampaignDeliveries.AsNoTracking().Where(d => d.OrgId == campaign.OrgId && d.ProfileId == profileId);
        var previous = await db.CampaignDeliveries.FirstOrDefaultAsync(d => d.OrgId == campaign.OrgId && d.CampaignId == campaign.Id && d.ProfileId == profileId, ct);
        if (previous != null)
            return previous.Status == "Retry" && previous.ContactId == contact.Id && previous.CreatedAt > now.AddHours(-23) ? previous : null;
        var (_, family) = await CrmProfileFamily.OfAsync(db, campaign.OrgId, profileId, ct);
        var merged = family.Where(id => id != profileId).ToList();
        var sentToMerged = 0;
        if (merged.Count > 0)
        {
            var mergedHistory = db.CampaignDeliveries.AsNoTracking().Where(d => d.OrgId == campaign.OrgId && merged.Contains(d.ProfileId));
            if (await mergedHistory.AnyAsync(d => d.CampaignId == campaign.Id, ct)) return null;
            sentToMerged = await mergedHistory.CountAsync(d => d.Month == month, ct);
        }
        var configuredLimit = configuration?.GetValue<int?>($"Marketing:Organizations:{campaign.OrgId:D}:MonthlyEmails")
            ?? configuration?.GetValue<int?>("Marketing:MonthlyOrganizationEmails");
        await using var transaction = configuredLimit.HasValue && db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(ct) : null;
        if (configuredLimit.HasValue)
        {
            if (db.Database.IsNpgsql())
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({campaign.OrgId.ToString()}, 981))", ct);
            if (await db.CampaignDeliveries.CountAsync(d => d.OrgId == campaign.OrgId && d.Month == month, ct) >= configuredLimit.Value)
                return null;
        }
        var perPerson = Math.Clamp(limit, 0, 2);
        for (int slot = 1; slot <= 2; slot++)
        {
            // Read again on every slot: after losing a slot to a concurrent send the person may already be at the limit.
            var used = await history.Where(d => d.Month == month).Select(d => d.Slot).ToListAsync(ct);
            if (used.Count + sentToMerged >= perPerson) return null;
            if (used.Contains(slot)) continue;
            var delivery = new CampaignDelivery
            {
                CampaignId = campaign.Id,
                OrgId = campaign.OrgId,
                ProfileId = profileId,
                ContactId = contact.Id,
                Month = month,
                Slot = slot,
                CreatedAt = now
            };
            db.CampaignDeliveries.Add(delivery);
            try
            {
                await db.SaveChangesAsync(ct);
                if (transaction != null) await transaction.CommitAsync(ct);
                return delivery;
            }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
            {
                db.Entry(delivery).State = EntityState.Detached;
                if (await history.AnyAsync(d => d.CampaignId == campaign.Id, ct)) return null;
            }
        }
        return null;
    }

    public Task SendCampaignAsync(Guid campaignId, CancellationToken cancellationToken = default) =>
        SendCampaignAsync(campaignId, null, cancellationToken);

    public async Task SendCampaignAsync(Guid campaignId, int? scheduleVersion, CancellationToken cancellationToken)
    {
        var campaign = await db.Campaigns
            .Include(c => c.Segment)
            .Where(c => c.Id == campaignId)
            .FirstOrDefaultAsync(cancellationToken);

        if (campaign is null)
        {
            logger.LogWarning("Campaign {CampaignId} not found, job aborted", campaignId);
            return;
        }

        if (scheduleVersion is { } version && version != campaign.ScheduleVersion)
        {
            logger.LogInformation(
                "Campaign {CampaignId}: the job of schedule {JobVersion} is stale (the campaign is at {Version}), nothing sent",
                campaignId, version, campaign.ScheduleVersion);
            return;
        }

        // Only a schedule sends: an approved campaign waits for one, and a stale job of an unscheduled campaign must find nothing to send.
        // Sending is a run of the same schedule that a retry of the provider interrupted.
        if (campaign.Status is not (CampaignStatus.Scheduled or CampaignStatus.Sending))
        {
            logger.LogWarning(
                "Campaign {CampaignId} status is {Status}, expected Scheduled or Sending",
                campaignId, campaign.Status);
            return;
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (campaign.Status == CampaignStatus.Scheduled && campaign.ScheduledAt > now) return;

        // The endpoints are closed by Features:CrmMarketing, but this job is the way a campaign leaves and a send scheduled
        // before the module was closed is still in Hangfire. With the flag off nothing is sent, whatever the key and the secret say: the job
        // ends here (it does not fail, so Hangfire does not retry it) and a campaign that was scheduled goes back to Approved, an explicit state
        // the host can schedule again once the module is on, instead of staying Scheduled for a send that will not happen.
        if (!featureFlags.IsEnabled(FeatureFlags.CrmMarketing))
        {
            logger.LogWarning(
                "Campaign {CampaignId} of org {OrgId} not sent: CRM is unavailable (status was {Status}; a scheduled campaign goes back to Approved)",
                campaignId, campaign.OrgId, campaign.Status);
            campaign.Status = CampaignStatus.Approved;
            campaign.ScheduledAt = null;
            campaign.ScheduleVersion++;
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var org = await db.Orgs.AsNoTracking().SingleOrDefaultAsync(o => o.Id == campaign.OrgId, cancellationToken);
        if (org is null || !CommercialModuleAccess.Allows(org, "crm", configuration))
        {
            await FailAsync(campaign, CampaignSendErrors.CrmUnavailable, null, cancellationToken);
            return;
        }

        if (!unsubscribeLinks.IsConfigured)
        {
            throw new EmailConfigurationException(
                $"Campaign {campaignId} not sent: {MarketingUnsubscribeLinks.SecretVariable} or App:PublicSiteBaseUrl is missing, " +
                "so the unsubscribe link cannot be built.");
        }

        // Sending first: from here an unschedule or a reschedule is refused instead of racing the job.
        if (campaign.Status != CampaignStatus.Sending)
        {
            campaign.Status = CampaignStatus.Sending;
            campaign.LastError = null;
            await db.SaveChangesAsync(cancellationToken);
        }

        var scope = new HostScope(campaign.OrgId);
        var audience = await BreakdownAsync(campaign, scope, cancellationToken);

        var identity = CampaignSenderIdentity.Of(org);
        var recipients = await ResolveAudienceAsync(campaign.SegmentId, campaign.OrgId, scope,
            campaign.PropertyId, applyMonthlyCap: false, cancellationToken);
        var limit = await db.Set<MarketingStudioSettings>().Where(s => s.OrgId == campaign.OrgId)
            .Select(s => (int?)s.MonthlyEmailLimit).SingleOrDefaultAsync(cancellationToken) ?? 2;
        int suppressed = 0, skipped = 0;
        foreach (var candidate in recipients)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var contact = await CampaignEmailContacts()
                .SingleOrDefaultAsync(c => c.OrgId == campaign.OrgId && c.Id == candidate.Id &&
                    c.GuestCrmProfileId == candidate.GuestCrmProfileId, cancellationToken);
            if (contact == null || await suppressionService.IsSuppressedAsync(campaign.OrgId, contact.Value, cancellationToken))
            {
                suppressed++;
                continue;
            }
            var delivery = await ReserveAsync(campaign, contact, limit, cancellationToken);
            if (delivery == null)
            {
                skipped++;
                continue;
            }
            if (!await CampaignEmailContacts()
                    .AnyAsync(c => c.Id == contact.Id && c.OrgId == campaign.OrgId && c.GuestCrmProfileId == delivery.ProfileId, cancellationToken) ||
                await suppressionService.IsSuppressedAsync(campaign.OrgId, contact.Value, cancellationToken))
            {
                delivery.Status = "Suppressed";
                await db.SaveChangesAsync(cancellationToken);
                continue;
            }
            var unsubscribe = unsubscribeLinks.Create(campaign.OrgId, contact.Value, delivery.Id);
            var enrichedBody = ComposeEmailBody(campaign.Body, campaignId, unsubscribe.PageUrl, identity.Sender,
                MarketingEmailFooter.CultureFor(contact.Language, org.DefaultLanguage));
            try
            {
                var result = await emailService.SendCampaignEmailAsync(contact.Value, campaign.Subject, enrichedBody, UnsubscribeHeaders(unsubscribe),
                    identity.FromName, delivery.Id, identity.ReplyTo);
                delivery.Status = result.Success ? "Sent" : result.IsTransient ? "Retry" : "Failed";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Provider outcome unknown for campaign delivery {DeliveryId}", delivery.Id);
                delivery.Status = "Unknown";
            }
            await db.SaveChangesAsync(cancellationToken);
        }
        var deliveries = db.CampaignDeliveries.Where(d => d.OrgId == campaign.OrgId && d.CampaignId == campaignId);
        campaign.SentCount = await deliveries.CountAsync(d => d.Status == "Sent", cancellationToken);
        // A contact suppressed between the reservation and the send is the consent working, not a failed delivery.
        campaign.ErrorCount = await deliveries.CountAsync(d => d.Status != "Sent" && d.Status != "Suppressed", cancellationToken);
        suppressed += await deliveries.CountAsync(d => d.Status == "Suppressed", cancellationToken);
        campaign.AudienceSnapshotJson = SnapshotJson(audience, campaign.SentCount, campaign.ErrorCount, suppressed, skipped);
        var retryWindow = timeProvider.GetUtcNow().UtcDateTime.AddHours(-23);
        if (await deliveries.AnyAsync(d => d.Status == "Retry" && d.CreatedAt > retryWindow, cancellationToken))
        {
            await db.SaveChangesAsync(cancellationToken);
            throw new InvalidOperationException("The email provider requested a retry; reserved deliveries retain their idempotency keys.");
        }

        // Nobody could receive it (consent, address, monthly limit): a campaign that sent no e-mail is not «Inviata», and it stays re-sendable.
        if (!await deliveries.AnyAsync(d => d.Status != "Suppressed", cancellationToken))
        {
            await FailAsync(campaign, CampaignSendErrors.NoRecipients, campaign.AudienceSnapshotJson, cancellationToken);
            return;
        }

        campaign.Status = CampaignStatus.Sent;
        campaign.SentAt = timeProvider.GetUtcNow().UtcDateTime;

        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Campaign {CampaignId} sent: {SentCount} successful, {ErrorCount} failed",
            campaignId, campaign.SentCount, campaign.ErrorCount);
    }

    public async Task FailSendAsync(Guid campaignId, int? scheduleVersion, string code, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        var campaign = await db.Campaigns.SingleOrDefaultAsync(c => c.Id == campaignId, cancellationToken);
        if (campaign is null || scheduleVersion is { } version && version != campaign.ScheduleVersion) return;
        if (campaign.Status is not (CampaignStatus.Scheduled or CampaignStatus.Sending)) return;
        var deliveries = db.CampaignDeliveries.Where(d => d.OrgId == campaign.OrgId && d.CampaignId == campaignId);
        campaign.SentCount = await deliveries.CountAsync(d => d.Status == "Sent", cancellationToken);
        campaign.ErrorCount = await deliveries.CountAsync(d => d.Status != "Sent" && d.Status != "Suppressed", cancellationToken);
        await FailAsync(campaign, code, campaign.AudienceSnapshotJson, cancellationToken);
    }

    private async Task FailAsync(Campaign campaign, string code, string? snapshotJson, CancellationToken ct)
    {
        campaign.Status = CampaignStatus.Failed;
        campaign.LastError = code;
        campaign.AudienceSnapshotJson = snapshotJson ?? campaign.AudienceSnapshotJson;
        await db.SaveChangesAsync(ct);
        logger.LogWarning("Campaign {CampaignId} of org {OrgId} failed: {Code}", campaign.Id, campaign.OrgId, code);
        await NotifyFailedAsync(campaign, ct);
    }

    // The person who approved the campaign is the one who expects it to leave: told on the phone, best effort (the campaign page says it too).
    // The campaign came through the approval queue, so the approver's choice for that queue (and the quiet hours) decides whether the push goes.
    private async Task NotifyFailedAsync(Campaign campaign, CancellationToken ct)
    {
        if (push is null || notificationPreferences is null || campaign.ApprovedBy is not { Length: > 0 } userId) return;
        try
        {
            var recipients = await notificationPreferences.ResolveAsync(new NotificationEventContext(
                campaign.OrgId,
                NotificationEventType.AiDraftToApprove,
                campaign.PropertyId,
                RequiredPermission: new NotificationPermission(OrgRoleCatalog.ShortRent, HostPermissions.Marketing),
                OnlyUserId: userId), ct);
            if (!recipients.Any(r => r.UserId == userId && r.NowChannels.HasFlag(NotificationChannels.MobilePush))) return;
            var text = EmailTemplates.CampaignFailedPush(EmailTemplates.DefaultCulture, campaign.Subject);
            push.Enqueue($"campaign-failed:{campaign.Id:N}:{campaign.ScheduleVersion}", PushAudience.User(campaign.OrgId, userId),
                new PushNotificationPayload(text.Title, text.Body, PushTypes.CampaignFailed, null, PushRoutes.Approvals()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The push about the failed campaign {CampaignId} could not be queued", campaign.Id);
        }
    }

    private async Task<AudienceBreakdown> BreakdownAsync(Campaign campaign, HostScope scope, CancellationToken ct)
    {
        try
        {
            var condition = await SegmentConditionAsync(campaign.SegmentId, campaign.OrgId, scope, ct);
            if (!MarketingSegmentRules.IsValid(condition, conditionEvaluator)) return AudienceBreakdown.Empty;
            var breakdown = audienceBreakdown ??
                new MarketingAudienceReasonBreakdown(db, timeProvider, conditionEvaluator, Options.Create(new GdprOptions()), featureFlags);
            return await breakdown.BreakdownAsync(condition, scope, campaign.PropertyId, ct);
        }
        catch (DomainRuleException)
        {
            return AudienceBreakdown.Empty;
        }
    }

    private string SnapshotJson(AudienceBreakdown audience, int sent, int failed, int suppressed, int skipped)
    {
        var leftOut = audience.Reasons.Where(r => r.Key != CrmContactRules.ReasonReachable && r.Value > 0).ToDictionary(r => r.Key, r => r.Value);
        return JsonSerializer.Serialize(new CampaignAudienceSnapshot(timeProvider.GetUtcNow().UtcDateTime,
            Math.Max(audience.Matching, audience.Eligible), audience.Eligible, audience.Reachable, leftOut, sent, failed, suppressed, skipped),
            SnapshotJsonOptions);
    }

    internal static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<AudienceReach> PreviewReachAsync(Guid segmentId, HostScope scope, Guid? propertyId, CancellationToken cancellationToken = default)
    {
        CheckScope(scope.OrgId, scope);
        return await ReachAsync(await SegmentConditionAsync(segmentId, scope.OrgId, scope, cancellationToken), scope, propertyId, cancellationToken);
    }

    public Task<AudienceReach> PreviewConditionReachAsync(Condition condition, HostScope scope, Guid? propertyId, CancellationToken cancellationToken = default) =>
        ReachAsync(condition, scope, propertyId, cancellationToken);

    private async Task<AudienceReach> ReachAsync(Condition condition, HostScope scope, Guid? propertyId, CancellationToken ct)
    {
        if (!MarketingSegmentRules.IsValid(condition, conditionEvaluator)) return new AudienceReach(0, 0, 0);
        var counts = await new MarketingAudienceQuery(db, timeProvider, Reachability).CountAsync(condition, scope, propertyId, ct);
        return new AudienceReach(counts.Reachable, counts.Eligible, Math.Max(counts.Matching, counts.Eligible));
    }

    internal static IReadOnlyDictionary<string, string> UnsubscribeHeaders(MarketingUnsubscribeLink link) =>
        link.OneClickUrl is { } oneClick
            ? new Dictionary<string, string>
            {
                ["List-Unsubscribe"] = $"<{oneClick}>",
                ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
            }
            : new Dictionary<string, string>();

    // Public so that the studio's preview draws the same body as the send, with a placeholder unsubscribe link. The footer comes after the
    // tracking parameters, so the sender's contacts and the opt-out link never carry them.
    public static string ComposeEmailBody(string body, Guid campaignId, string unsubscribeUrl, MarketingSender sender, CultureInfo culture)
    {
        var utmParams = $"utm_source=campaign&utm_medium=email&utm_campaign={campaignId}";
        body = AddUtmParametersToLinks(body, utmParams);
        return MarketingEmailHtml.WithFooter(body, MarketingEmailFooter.Html(sender, unsubscribeUrl, culture));
    }

    private static string AddUtmParametersToLinks(string html, string utmParams)
    {
        var pattern = @"<a\s+([^>]*\s+)?href\s*=\s*[""']([^""']+?)[""']";

        return System.Text.RegularExpressions.Regex.Replace(html, pattern, match =>
        {
            var fullMatch = match.Value;
            var url = match.Groups[2].Value;

            if (url.Contains("utm_source=") ||
                !(url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                  url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                return fullMatch;
            }

            // The parameters go before the fragment: after it the browser never sends them and the visit is not attributed.
            var hash = url.IndexOf('#');
            var path = hash >= 0 ? url[..hash] : url;
            var fragment = hash >= 0 ? url[hash..] : "";
            var separator = path.Contains('?') ? "&amp;" : "?";
            var enrichedUrl = path + separator + utmParams.Replace("&", "&amp;") + fragment;

            return fullMatch.Replace($"\"{url}\"", $"\"{enrichedUrl}\"")
                            .Replace($"'{url}'", $"'{enrichedUrl}'");
        });
    }
}
