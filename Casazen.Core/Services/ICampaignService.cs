using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Models;

namespace Casazen.Core.Services;

public interface ICampaignService
{
    Task<Campaign> CreateDraftAsync(
        Guid orgId,
        Guid segmentId,
        string subject,
        string body,
        bool isAiGenerated,
        CancellationToken cancellationToken = default, Guid? propertyId = null);

    Task SubmitForApprovalAsync(Guid campaignId, Guid orgId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Approves a campaign that waits for the decision of the approval queue: <c>PendingApproval</c> becomes <c>Approved</c>, with the
    /// subject and the body the host edited in the queue when it edited them (<paramref name="subject"/> and <paramref name="body"/> both, or neither). It is
    /// the one place that sets <c>Approved</c> (<see cref="ScheduleAsync"/> needs it). A time that was asked for and has passed while the campaign waited is
    /// dropped (<c>ScheduledAt</c> is <c>null</c> in the answer: approved, to be scheduled again by the host). Repeating it is safe: a campaign already
    /// <c>Approved</c> or <c>Scheduled</c> is returned as it is but for the edit of this call, which is applied (the text the host approved last is the one that goes out), so a
    /// retry after a failed scheduling finds the work done.
    /// 422 <c>campaign_not_found</c>; 409 <c>campaign_not_pending_approval</c> for a draft or a campaign already sent.
    /// </summary>
    /// <param name="campaignId">Campaign ID.</param>
    /// <param name="orgId">Organization ID for tenant verification.</param>
    /// <param name="subject">The edited subject line, or <c>null</c> to keep the campaign's.</param>
    /// <param name="body">The edited body, or <c>null</c> to keep the campaign's.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="approvedBy">The user who approved it, kept on the campaign for its timeline.</param>
    /// <returns>The campaign as it is after the approval.</returns>
    Task<Campaign> MarkApprovedAsync(
        Guid campaignId,
        Guid orgId,
        string? subject,
        string? body,
        CancellationToken cancellationToken = default,
        string? approvedBy = null);

    /// <summary>
    /// Returns a campaign whose approval was rejected (or whose item expired) to a draft: <c>PendingApproval</c> becomes <c>Draft</c>, so the host can change it and
    /// submit it again. An approval that went halfway (the campaign <c>Approved</c> or <c>Scheduled</c> while its item was still waiting: the item could not be saved, or the schedule
    /// failed) is undone too, with its time (<c>ScheduledAt</c> is <c>null</c>): a rejected campaign is never left approved or scheduled, and a send job still waiting finds a draft and
    /// sends nothing. Repeating it is safe, and a campaign in any other state (already a draft, sent, or gone) is left as it is.
    /// </summary>
    Task ReturnToDraftAsync(Guid campaignId, Guid orgId, CancellationToken cancellationToken = default);

    Task ScheduleAsync(Guid campaignId, DateTime scheduledAt, Guid orgId, CancellationToken cancellationToken = default);

    Task<List<string>> GetRecipientsAsync(
        Guid segmentId,
        Guid orgId,
        HostScope scope,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The segment is evaluated again at send time and filtered by consent and suppression, so a guest who withdrew after the scheduling is
    /// not written to. The links carry UTM parameters and the e-mail a one-click unsubscribe link. No tracking pixel: open and click tracking
    /// stay off on the sending domain, and link visits are counted only in total by <c>/api/marketing/visit</c>, with no recipient identifier.
    /// While <c>Features:CrmMarketing</c> is off it sends nothing: it logs a warning, returns without failing (the Hangfire job is not retried)
    /// and puts a scheduled campaign back to <c>Approved</c>, so the host can schedule it again once the module is on.
    /// </summary>
    Task SendCampaignAsync(Guid campaignId, CancellationToken cancellationToken = default);

    // The send of a job scheduled with ScheduleVersion: a job of an older schedule (rescheduled, unscheduled, back to a draft) sends nothing.
    // A null version is a job stored before the versions existed, sent without the check.
    Task SendCampaignAsync(Guid campaignId, int? scheduleVersion, CancellationToken cancellationToken);

    // The last attempt of the send job failed: the campaign ends Failed with the code, never stays «in invio».
    Task FailSendAsync(Guid campaignId, int? scheduleVersion, string code, CancellationToken cancellationToken);

    Task<AudienceReach> PreviewReachAsync(Guid segmentId, HostScope scope, Guid? propertyId, CancellationToken cancellationToken = default);

    Task<AudienceReach> PreviewConditionReachAsync(Condition condition, HostScope scope, Guid? propertyId, CancellationToken cancellationToken = default);
}

// Reachable is what a send would reach now; Eligible is the same before the monthly e-mail cap, which a later month resets; Matching
// counts every guest the rules select, so a group whose guests gave no consent reads "0 of 12" instead of looking empty.
public sealed record AudienceReach(int Reachable, int Eligible, int Matching);
