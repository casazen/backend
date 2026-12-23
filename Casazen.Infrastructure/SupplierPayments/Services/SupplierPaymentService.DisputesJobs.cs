using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Email.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The dispute step of the funds job (SP-15c-c, <see cref="IServiceDisputeJobService"/>, run by <c>service-funds</c> every five minutes): it sends to the
/// admins the disputes whose supplier did not reply in time, tells them when their target passed or when the refund of a decision did not go through,
/// opens the complaint for a job nobody marked completed once the time agreed for it ended (the no-show, VT-D16), and decides for the customer
/// every dispute still open <c>DisputeCloseHours</c> after it was opened (decision of the product owner, 2026-12-09: a dispute closes within the day).
/// </summary>
/// <remarks>
/// <para>The only money it moves is the refund of a dispute nobody decided within the day, decided for the customer exactly as an admin would decide
/// it with no amount (everything that can be given back, the commission kept) and sent to Stripe after the commit. Otherwise it moves the state of a
/// dispute (<c>AwaitingSupplier</c> → <c>AwaitingDecision</c>) and, for a no-show, the status of a payment from <c>Held</c> to <c>Disputed</c>. Each dispute is handled by
/// the same methods as the request that would have handled it, under the payment lock of its request and read again after it, with the change tracker
/// cleared before it, so a run that overlaps another run, a reply or an admin's decision finds the dispute already changed and skips it. An error on one is
/// logged and counted, and the others go on. Always scheduled, whatever the state of the flag <c>SupplierOnlinePayments</c>.</para>
/// </remarks>
public sealed partial class SupplierPaymentService
{
    public async Task<ServiceDisputesRun> RunDisputesAsync(CancellationToken cancellationToken = default)
    {
        int reached = 0, overdue = 0, refundAlerts = 0, noShows = 0, errors = 0, closed = 0, aiAssessed = 0, aiApplied = 0;
        var now = Now();

        // A due AI decision applies before the end-of-day default, so a dispute the AI decided is not closed for the customer instead. It applies
        // with the flag off too: the parties were told it would, and only new assessments stop.
        var (applied, failedToApply) = await ApplyDueAiDecisionsAsync(now, cancellationToken);
        aiApplied += applied;
        errors += failedToApply;

        var closeBefore = now - options.Value.DisputeClose;
        var expired = await db.ServicePaymentDisputes
            .AsNoTracking()
            .Where(d => d.Status == ServiceDisputeStatus.AwaitingSupplier || d.Status == ServiceDisputeStatus.AwaitingDecision)
            .Where(d => d.OpenedAt <= closeBefore)
            .Where(d => d.HumanReviewRequestedAt == null || d.DecisionDueAt == null || d.DecisionDueAt <= now)
            .OrderBy(d => d.OpenedAt)
            .Take(ServicePaymentLimits.SyncBatchSize)
            .Select(d => new DisputeRef(d.Id, d.ServiceRequestId))
            .ToListAsync(cancellationToken);
        foreach (var candidate in expired)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await CloseForCustomerAsync(candidate, cancellationToken))
                    closed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                errors++;
                db.ChangeTracker.Clear();
                logger.LogError(ex, "Dispute {DisputeId} could not be closed for the customer at the end of its day; the next run tries again", candidate.Id);
            }
        }

        var waiting = await db.ServicePaymentDisputes
            .AsNoTracking()
            .Where(d => d.Status == ServiceDisputeStatus.AwaitingSupplier && d.SupplierReplyDueAt <= now)
            .OrderBy(d => d.SupplierReplyDueAt)
            .Take(ServicePaymentLimits.SyncBatchSize)
            .Select(d => new DisputeRef(d.Id, d.ServiceRequestId))
            .ToListAsync(cancellationToken);
        foreach (var candidate in waiting)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await ReachAdminsAsync(candidate, cancellationToken))
                    reached++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                errors++;
                db.ChangeTracker.Clear();
                logger.LogError(ex, "Dispute {DisputeId} could not be sent to the admins; the next run tries again", candidate.Id);
            }
        }

        if (AiTriageOn)
        {
            var (assessedNow, failed) = await AssessDisputesAsync(cancellationToken);
            aiAssessed += assessedNow;
            errors += failed;
        }

        var late = await db.ServicePaymentDisputes
            .AsNoTracking()
            .Where(d => d.Status == ServiceDisputeStatus.AwaitingDecision
                        && d.DecisionOverdueAlertedAt == null
                        && d.DecisionDueAt != null
                        && d.DecisionDueAt <= now)
            .OrderBy(d => d.DecisionDueAt)
            .Take(ServicePaymentLimits.SyncBatchSize)
            .Select(d => new DisputeRef(d.Id, d.ServiceRequestId))
            .ToListAsync(cancellationToken);
        foreach (var candidate in late)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await AlertOverdueAsync(candidate, cancellationToken))
                    overdue++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                errors++;
                db.ChangeTracker.Clear();
                logger.LogError(ex, "The overdue alert of dispute {DisputeId} could not be recorded; the next run tries again", candidate.Id);
            }
        }

        var alertBefore = now - TimeSpan.FromMinutes(options.Value.DisputeRefundAlertMinutes);
        var undone = await db.ServicePaymentDisputes
            .AsNoTracking()
            .Where(d => d.Status == ServiceDisputeStatus.ResolvedForCustomer
                        && d.SettledAt == null
                        && d.RefundAlertedAt == null
                        && d.ResolvedAt != null
                        && d.ResolvedAt <= alertBefore)
            .OrderBy(d => d.ResolvedAt)
            .Take(ServicePaymentLimits.SyncBatchSize)
            .Select(d => new DisputeRef(d.Id, d.ServiceRequestId))
            .ToListAsync(cancellationToken);
        foreach (var candidate in undone)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await AlertRefundIncompleteAsync(candidate, cancellationToken))
                    refundAlerts++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                errors++;
                db.ChangeTracker.Clear();
                logger.LogError(ex, "The refund of dispute {DisputeId} could not be checked; the next run tries again", candidate.Id);
            }
        }

        var cutoff = now - options.Value.DisputeNoShow;
        // The appointment is the start. Only an agreed end followed by the grace period can trigger a case.
        var pending =
            from p in db.ServiceRequestPayments.AsNoTracking()
                .Where(p => p.FundsModel == ServiceFundsModel.PlatformHeld && p.Status == ServicePaymentStatus.Held)
            join r in db.ServiceRequests.IgnoreQueryFilters() on p.ServiceRequestId equals r.Id
            where (r.Status == ServiceRequestStatus.PresoInCarico || r.Status == ServiceRequestStatus.InCorso)
                  && r.CompletedAt == null && r.ScheduledEndUtc != null
                  && (r.ScheduledStartUtc == null || r.ScheduledStartUtc < r.ScheduledEndUtc)
                  && !db.ServicePaymentDisputes.Where(d => d.ServiceRequestPaymentId == p.Id).Any()
            select new { Payment = p, Request = r };

        var remindBefore = now - TimeSpan.FromHours(1);
        var due = pending.Where(x => x.Request.ScheduledEndUtc > cutoff && x.Request.ScheduledEndUtc <= remindBefore
                                    && x.Request.CompletionReminderForEndUtc != x.Request.ScheduledEndUtc);
        var reminders = await due.OrderBy(x => x.Request.ScheduledEndUtc)
            .Select(x => x.Request.Id).Take(ServicePaymentLimits.SyncBatchSize).ToListAsync(cancellationToken);
        foreach (var id in reminders)
        {
            db.ChangeTracker.Clear();
            try
            {
                var job = await UnderPaymentLockAsync(id, async () =>
                {
                    var item = await due.AsTracking().FirstOrDefaultAsync(x => x.Request.Id == id, cancellationToken);
                    if (item is not null)
                        item.Request.CompletionReminderForEndUtc = item.Request.ScheduledEndUtc;
                    return item;
                }, cancellationToken);
                if (job is null)
                    continue;

                var end = job.Request.ScheduledEndUtc!.Value;
                var context = await ReadContextAsync(job.Payment, cancellationToken);
                await PushToSupplierAsync(job.Payment, PushDeliveryKeys.ServiceCompletionReminder(id, end), PushTypes.ServiceCompletionReminder,
                    culture => EmailTemplates.ServiceCompletionReminderPush(culture, context.ServiceName), cancellationToken);
                var supplier = await ReadSupplierEmailAsync(job.Payment.SupplierOrgId, cancellationToken);
                if (!string.IsNullOrWhiteSpace(supplier))
                {
                    var email = EmailTemplates.ServiceCompletionReminder(await ReadOrgCultureAsync(job.Payment.SupplierOrgId, cancellationToken),
                        context.ServiceName, ServiceDisputeRules.NoShowOpensAt(end, options.Value.DisputeNoShow), links.SupplierRequest(id));
                    if (!emailQueue.Enqueue(supplier, email, EmailTemplates.Names.ServiceCompletionReminder))
                        logger.LogWarning("Completion reminder email not queued for request {RequestId}", id);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                errors++;
                db.ChangeTracker.Clear();
                logger.LogError(ex, "Could not remind supplier to complete request {RequestId}", id);
            }
        }

        var missed = await pending.Where(x => x.Request.ScheduledEndUtc <= cutoff)
            .OrderBy(x => x.Request.ScheduledEndUtc)
            .Select(x => new PaymentRef(x.Payment.Id, x.Request.Id))
            .Take(ServicePaymentLimits.SyncBatchSize)
            .ToListAsync(cancellationToken);
        foreach (var candidate in missed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var opened = await OpenCoreAsync(
                    new DisputeOpening(
                        candidate.ServiceRequestId,
                        ServiceDisputeOpener.System,
                        ServiceDisputeReason.NotDone,
                        Text: null,
                        ActorOrgId: null,
                        ActorUserId: null,
                        BySystem: true),
                    cancellationToken);
                if (opened is not null)
                    noShows++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                errors++;
                db.ChangeTracker.Clear();
                logger.LogError(ex, "The no-show complaint of request {RequestId} could not be opened; the next run tries again", candidate.ServiceRequestId);
            }
        }

        // Repair earlier decisions that left the job active. Never repeat the refund, penalty or notifications.
        var unfinished = await (
            from d in db.ServicePaymentDisputes.AsNoTracking().Where(d => d.Status == ServiceDisputeStatus.ResolvedForCustomer)
            join r in db.ServiceRequests.IgnoreQueryFilters() on d.ServiceRequestId equals r.Id
            where d.NoShow && d.ResolvedAt != null
                  && d.RefundTargetCents >= (d.ServiceRequestPayment.CommissionAddedToPrice && !d.ServiceRequestPayment.Guaranteed
                      ? d.ServiceRequestPayment.AmountCents : d.ServiceRequestPayment.NetCents)
                  && d.ServiceRequestPayment.ServiceRequestId == r.Id
                  && (r.Status == ServiceRequestStatus.PresoInCarico || r.Status == ServiceRequestStatus.InCorso)
            orderby d.ResolvedAt
            select new { d.ServiceRequestId, d.ResolvedAt })
            .Take(ServicePaymentLimits.SyncBatchSize)
            .ToListAsync(cancellationToken);
        foreach (var job in unfinished)
        {
            db.ChangeTracker.Clear();
            try
            {
                await UnderPaymentLockAsync(job.ServiceRequestId,
                    () => CloseDisputedJobAsync(job.ServiceRequestId, job.ResolvedAt!.Value, cancellationToken), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                errors++;
                db.ChangeTracker.Clear();
                logger.LogError(ex, "Could not close disputed request {RequestId}", job.ServiceRequestId);
            }
        }

        return new ServiceDisputesRun(reached, overdue, refundAlerts, noShows, errors, closed, aiAssessed, aiApplied);
    }

    // Under the payment lock. The decision ends the job even if the refund is still processing.
    private async Task<bool> CloseDisputedJobAsync(Guid requestId, DateTime resolvedAt, CancellationToken cancellationToken)
    {
        var job = await db.ServiceRequests.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.Id == requestId, cancellationToken);
        if (job is not { Status: ServiceRequestStatus.PresoInCarico or ServiceRequestStatus.InCorso })
            return false;

        job.Status = ServiceRequestStatus.Annullato;
        job.CancelledAt = resolvedAt;
        job.CancelledBy = ServiceRequestActorParty.System;
        job.CancellationReason = ServiceRequestCancellationReasons.DisputeResolved;
        job.UpdatedAt = Now();
        return true;
    }

    internal const string DisputeCloseActor = "system:dispute-close";

    private async Task<bool> CloseForCustomerAsync(DisputeRef candidate, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        ServiceRequestPaymentRefund? reserved = null;
        ServicePaymentDispute? dispute;
        ServiceDisputeStatus outcome;
        var now = Now();
        await using (var transaction = await LockAsync(candidate.ServiceRequestId, cancellationToken))
        {
            dispute = await db.ServicePaymentDisputes.Where(d => d.Id == candidate.Id).FirstOrDefaultAsync(cancellationToken);
            if (dispute is null || !ServiceDisputeRules.CloseTermPassed(dispute.Status, dispute.OpenedAt, options.Value.DisputeClose, now))
                return false;

            // A party asked a person instead of the AI: the staff has its own time, and the request must not turn into a full refund.
            if (dispute.HumanReviewRequestedAt is not null && dispute.DecisionDueAt > now)
                return false;

            var payment = await LoadPaymentAsync(dispute.ServiceRequestPaymentId, cancellationToken);
            if (payment is null || payment.FundsModel != ServiceFundsModel.PlatformHeld)
            {
                logger.LogError("Dispute {DisputeId} passed its day but its payment cannot be decided by the system: an admin has to look at it", candidate.Id);
                return false;
            }

            // Nobody of the staff decided in the time a party asked for: the decision the AI announced stands, as it would have without the request,
            // so asking for a person never costs the one who asked nor rewards the other side.
            if (dispute.HumanReviewRequestedAt is not null && dispute.AiOutcome is { } announced)
            {
                outcome = announced;
                if (announced == ServiceDisputeStatus.ResolvedForSupplier)
                    await ResumeSupplierPaymentAsync(payment, dispute, now, cancellationToken);
                else
                    reserved = await DecideForCustomerAsync(payment, dispute, dispute.AiRefundCents, DisputeCloseActor, now, cancellationToken);
                dispute.DecidedByAi = true;
            }
            else
            {
                outcome = ServiceDisputeStatus.ResolvedForCustomer;
                reserved = await DecideForCustomerAsync(payment, dispute, requestedCents: null, DisputeCloseActor, now, cancellationToken);
            }

            RecordResolution(dispute, outcome, DisputeCloseActor, note: null, now);
            dispute.AiAppliesAt = null;

            await SaveAsync(cancellationToken);
            await CommitAsync(transaction, cancellationToken);
        }

        logger.LogWarning(
            "Dispute {DisputeId} of request {RequestId} was not decided in time: closed {Outcome} by the system, {RefundCents} cents to the payer",
            dispute.Id, dispute.ServiceRequestId, outcome, dispute.DecidedRefundCents ?? 0);

        await AfterResolutionAsync(dispute, outcome, reserved, now, cancellationToken);
        return true;
    }

    private async Task<bool> ReachAdminsAsync(DisputeRef candidate, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        ServicePaymentNotice? notice = null;
        var done = await UnderPaymentLockAsync(
            candidate.ServiceRequestId,
            async () =>
            {
                var dispute = await db.ServicePaymentDisputes.Where(d => d.Id == candidate.Id).FirstOrDefaultAsync(cancellationToken);
                var now = Now();
                if (dispute is null || !ServiceDisputeRules.ReplyTermPassed(dispute.Status, dispute.SupplierReplyDueAt, now))
                    return false;

                dispute.Status = ServiceDisputeStatus.AwaitingDecision;
                dispute.DecisionDueAt = ServiceDisputeRules.DecisionDueAt(now, options.Value.DisputeDecisionTarget);
                dispute.UpdatedAt = now;
                notice = new ServicePaymentNotice(
                    ServicePaymentNoticeKind.DisputeAdminAlert, dispute.ServiceRequestPaymentId, Detail: DisputeAlertCodes.NoReply, DisputeId: dispute.Id);
                logger.LogInformation("Dispute {DisputeId}: the supplier did not reply in time, it goes to the admins", dispute.Id);
                return true;
            },
            cancellationToken);

        if (notice is not null)
            await CompleteAsync([notice], CancellationToken.None);

        return done;
    }

    private async Task<bool> AlertOverdueAsync(DisputeRef candidate, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        ServicePaymentNotice? notice = null;
        var done = await UnderPaymentLockAsync(
            candidate.ServiceRequestId,
            async () =>
            {
                var dispute = await db.ServicePaymentDisputes.Where(d => d.Id == candidate.Id).FirstOrDefaultAsync(cancellationToken);
                var now = Now();
                if (dispute is null
                    || !ServiceDisputeRules.DecisionOverdue(dispute.Status, dispute.DecisionDueAt, dispute.DecisionOverdueAlertedAt, now))
                    return false;

                dispute.DecisionOverdueAlertedAt = now;
                dispute.UpdatedAt = now;
                notice = new ServicePaymentNotice(
                    ServicePaymentNoticeKind.DisputeAdminAlert, dispute.ServiceRequestPaymentId, Detail: DisputeAlertCodes.Overdue, DisputeId: dispute.Id);
                logger.LogError("Dispute {DisputeId} has waited for a decision longer than the target: an admin has to decide it", dispute.Id);
                return true;
            },
            cancellationToken);

        if (notice is not null)
            await CompleteAsync([notice], CancellationToken.None);

        return done;
    }

    /// <summary>
    /// The refund of a decision for the customer has not gone through (Stripe refused it, or it was never sent and none is waiting): records it and tells the
    /// admins, once. A decision whose payment has in the meantime given back what it asked for is settled here (the safety net of the hook that runs with the
    /// refund) and not alerted. Under the lock, read again.
    /// </summary>
    private async Task<bool> AlertRefundIncompleteAsync(DisputeRef candidate, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        ServicePaymentNotice? notice = null;
        var done = await UnderPaymentLockAsync(
            candidate.ServiceRequestId,
            async () =>
            {
                var dispute = await db.ServicePaymentDisputes.Where(d => d.Id == candidate.Id).FirstOrDefaultAsync(cancellationToken);
                if (dispute is not { Status: ServiceDisputeStatus.ResolvedForCustomer, SettledAt: null, RefundAlertedAt: null })
                    return false;

                var payment = await LoadPaymentAsync(dispute.ServiceRequestPaymentId, cancellationToken);
                if (payment is null)
                    return false;

                var now = Now();
                if (dispute.RefundTargetCents is { } target && ServiceDisputeRules.RefundDone(payment.RefundedCents, target))
                {
                    await SettleDecidedDisputeAsync(payment, now, cancellationToken);
                    return false;
                }

                var refunds = await LoadRefundsAsync(payment.Id, cancellationToken);
                var inProgress = (int)Math.Min(refunds.Where(IsInProgress).Sum(r => (long)r.AmountCents), int.MaxValue);
                if (!ServiceDisputeRules.RefundAlertDue(
                        dispute.Status,
                        dispute.ResolvedAt,
                        dispute.SettledAt,
                        dispute.RefundAlertedAt,
                        payment.RefundedCents,
                        dispute.RefundTargetCents ?? 0,
                        inProgress,
                        TimeSpan.FromMinutes(options.Value.DisputeRefundAlertMinutes),
                        now))
                    return false;

                dispute.RefundAlertedAt = now;
                dispute.UpdatedAt = now;
                notice = new ServicePaymentNotice(
                    ServicePaymentNoticeKind.DisputeAdminAlert, payment.Id, Detail: DisputeAlertCodes.RefundIncomplete, DisputeId: dispute.Id);
                logger.LogError(
                    "Dispute {DisputeId} was decided for the customer but its refund did not go through; payment {PaymentId} stays disputed. An admin has to look at it",
                    dispute.Id, payment.Id);
                return true;
            },
            cancellationToken);

        if (notice is not null)
            await CompleteAsync([notice], CancellationToken.None);

        return done;
    }
}
