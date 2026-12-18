using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.ServiceRequests;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Contracts;
using Casazen.Core.SupplierPayments.Enums;
using Casazen.Core.Suppliers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public sealed partial class SupplierPaymentService
{
    internal const string DisputeAiActor = "system:dispute-ai";

    private const int AiBatchSize = 5;

    public async Task<ServiceDisputePayerView> RequestHumanReviewAsPayerAsync(
        Guid serviceRequestId,
        Guid hostOrgId,
        CancellationToken cancellationToken = default)
    {
        var dispute = await RequestHumanReviewAsync(
            serviceRequestId,
            ServiceDisputeParty.Payer,
            payment => EnsureOwnPayment(payment, ServiceDisputeOpener.Host, hostOrgId),
            cancellationToken);
        return await PayerViewAsync(dispute, cancellationToken);
    }

    public async Task<ServiceDisputePayerView> RequestHumanReviewAsCustomerAsync(Guid serviceRequestId, CancellationToken cancellationToken = default)
    {
        var dispute = await RequestHumanReviewAsync(
            serviceRequestId,
            ServiceDisputeParty.Payer,
            payment => EnsureOwnPayment(payment, ServiceDisputeOpener.Customer, hostOrgId: null),
            cancellationToken);
        return await PayerViewAsync(dispute, cancellationToken);
    }

    public async Task<ServiceDisputeSupplierView> RequestHumanReviewAsSupplierAsync(
        Guid serviceRequestId,
        Guid supplierOrgId,
        CancellationToken cancellationToken = default)
    {
        var dispute = await RequestHumanReviewAsync(
            serviceRequestId,
            ServiceDisputeParty.Supplier,
            payment =>
            {
                if (payment.SupplierOrgId != supplierOrgId)
                    throw ServiceDisputeErrors.DisputeNotFound();
            },
            cancellationToken);
        return await SupplierViewAsync(dispute, cancellationToken);
    }

    private async Task<ServicePaymentDispute> RequestHumanReviewAsync(
        Guid serviceRequestId,
        ServiceDisputeParty party,
        Action<ServiceRequestPayment> ensureParty,
        CancellationToken cancellationToken)
    {
        var latest = await FindLatestHeldAsync(serviceRequestId, cancellationToken);
        if (latest is not { } known)
            throw ServiceDisputeErrors.DisputeNotFound();

        db.ChangeTracker.Clear();
        ServicePaymentDispute dispute;
        await using (var transaction = await LockAsync(serviceRequestId, cancellationToken))
        {
            var payment = await LoadPaymentAsync(known.Id, cancellationToken);
            if (payment is not { FundsModel: ServiceFundsModel.PlatformHeld })
                throw ServiceDisputeErrors.DisputeNotFound();

            ensureParty(payment);

            dispute = await LatestDisputeOfAsync(payment.Id, cancellationToken) ?? throw ServiceDisputeErrors.DisputeNotFound();
            if (dispute.HumanReviewRequestedAt is not null && ServiceDisputeRules.IsOpen(dispute.Status))
                return dispute;

            if (!ServiceDisputeAiRules.CanRequestHumanReview(dispute.Status, dispute.AiAppliesAt, dispute.HumanReviewRequestedAt))
                throw ServiceDisputeErrors.HumanReviewNotAvailable();

            var now = Now();
            dispute.HumanReviewRequestedAt = now;
            dispute.HumanReviewRequestedBy = party;
            dispute.AiAppliesAt = null;
            dispute.DecisionDueAt = ServiceDisputeRules.DecisionDueAt(now, options.Value.DisputeDecisionTarget);
            dispute.DecisionOverdueAlertedAt = null;
            dispute.UpdatedAt = now;

            await SaveAsync(cancellationToken);
            await CommitAsync(transaction, cancellationToken);
        }

        logger.LogInformation(
            "Dispute {DisputeId} of request {RequestId}: the {Party} asked a person to decide instead of the AI", dispute.Id, dispute.ServiceRequestId, party);

        await CompleteAsync(
            [new ServicePaymentNotice(
                ServicePaymentNoticeKind.DisputeAdminAlert, dispute.ServiceRequestPaymentId, Detail: DisputeAlertCodes.HumanReview, DisputeId: dispute.Id)],
            CancellationToken.None);
        return dispute;
    }

    private async Task<(int Applied, int Errors)> ApplyDueAiDecisionsAsync(DateTime now, CancellationToken cancellationToken)
    {
        int applied = 0, errors = 0;
        var due = await db.ServicePaymentDisputes
            .AsNoTracking()
            .Where(d => d.Status == ServiceDisputeStatus.AwaitingDecision
                        && d.AiAppliesAt != null
                        && d.AiAppliesAt <= now
                        && d.HumanReviewRequestedAt == null)
            .OrderBy(d => d.AiAppliesAt)
            .Take(ServicePaymentLimits.SyncBatchSize)
            .Select(d => new DisputeRef(d.Id, d.ServiceRequestId))
            .ToListAsync(cancellationToken);
        foreach (var candidate in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await ApplyAiDecisionAsync(candidate, cancellationToken))
                    applied++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                errors++;
                db.ChangeTracker.Clear();
                logger.LogError(ex, "The AI decision of dispute {DisputeId} could not be applied; the next run tries again", candidate.Id);
            }
        }

        return (applied, errors);
    }

    private async Task<bool> ApplyAiDecisionAsync(DisputeRef candidate, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        ServiceRequestPaymentRefund? reserved = null;
        ServicePaymentDispute? dispute;
        ServiceDisputeStatus outcome;
        var now = Now();
        await using (var transaction = await LockAsync(candidate.ServiceRequestId, cancellationToken))
        {
            dispute = await db.ServicePaymentDisputes.Where(d => d.Id == candidate.Id).FirstOrDefaultAsync(cancellationToken);
            if (dispute is not { Status: ServiceDisputeStatus.AwaitingDecision, HumanReviewRequestedAt: null, AiAppliesAt: { } appliesAt, AiOutcome: { } decided }
                || appliesAt > now)
            {
                return false;
            }

            outcome = decided;
            var payment = await LoadPaymentAsync(dispute.ServiceRequestPaymentId, cancellationToken);
            try
            {
                if (payment is not { FundsModel: ServiceFundsModel.PlatformHeld })
                    throw ServiceDisputeErrors.PaymentNotDecidable();

                if (outcome == ServiceDisputeStatus.ResolvedForSupplier)
                    await ResumeSupplierPaymentAsync(payment, dispute, now, cancellationToken);
                else
                    reserved = await DecideForCustomerAsync(payment, dispute, dispute.AiRefundCents, DisputeAiActor, now, cancellationToken);
            }
            catch (DomainException ex) when (ex is DomainRuleException or DomainConflictException)
            {
                // The money moved since the AI read the dispute (a refund, a release): its decision no longer fits, so a person decides.
                db.ChangeTracker.Clear();
                var stale = await db.ServicePaymentDisputes.Where(d => d.Id == candidate.Id).FirstAsync(cancellationToken);
                stale.AiAppliesAt = null;
                stale.AiHold = ServiceDisputeAiHold.Changed;
                stale.UpdatedAt = now;
                await SaveAsync(cancellationToken);
                await CommitAsync(transaction, cancellationToken);
                logger.LogWarning("Dispute {DisputeId}: the AI decision no longer fits the payment ({Code}); the staff decides", candidate.Id, ex.Code);
                return false;
            }

            RecordResolution(dispute, outcome, DisputeAiActor, note: null, now);
            dispute.DecidedByAi = true;
            dispute.AiAppliesAt = null;

            await SaveAsync(cancellationToken);
            await CommitAsync(transaction, cancellationToken);
        }

        logger.LogWarning(
            "Dispute {DisputeId} of request {RequestId} decided by the AI ({Confidence}%): {Outcome}, {RefundCents} cents to the payer",
            dispute.Id, dispute.ServiceRequestId, dispute.AiConfidence, outcome, dispute.DecidedRefundCents ?? 0);

        await AfterResolutionAsync(dispute, outcome, reserved, now, cancellationToken);
        return true;
    }

    private async Task<(int Assessed, int Errors)> AssessDisputesAsync(CancellationToken cancellationToken)
    {
        int assessed = 0, errors = 0;
        var waiting = await db.ServicePaymentDisputes
            .AsNoTracking()
            .Where(d => d.Status == ServiceDisputeStatus.AwaitingDecision && d.AiAssessedAt == null && d.HumanReviewRequestedAt == null)
            .OrderBy(d => d.OpenedAt)
            .Take(AiBatchSize)
            .Select(d => new DisputeRef(d.Id, d.ServiceRequestId))
            .ToListAsync(cancellationToken);
        foreach (var candidate in waiting)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await AssessDisputeAsync(candidate, cancellationToken))
                    assessed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                errors++;
                db.ChangeTracker.Clear();
                logger.LogError(ex, "Dispute {DisputeId} could not be read by the AI; the next run tries again", candidate.Id);
            }
        }

        return (assessed, errors);
    }

    private async Task<bool> AssessDisputeAsync(DisputeRef candidate, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var snapshot = await db.ServicePaymentDisputes.AsNoTracking().Where(d => d.Id == candidate.Id).FirstOrDefaultAsync(cancellationToken);
        if (snapshot is not { Status: ServiceDisputeStatus.AwaitingDecision, AiAssessedAt: null, HumanReviewRequestedAt: null })
            return false;

        var disputeCase = await BuildDisputeCaseAsync(snapshot, cancellationToken);
        var policy = disputeAiSettings is null ? ServiceDisputeAiPolicy.Default : await disputeAiSettings.GetPolicyAsync(cancellationToken);

        // The model is called outside the payment lock: it can take seconds, and the lock guards money, not this note.
        var assessment = disputeAssessor is null
            ? ServiceDisputeAiAssessment.NotAvailable
            : await disputeAssessor.AssessAsync(disputeCase, cancellationToken);

        db.ChangeTracker.Clear();
        ServicePaymentDispute dispute;
        var now = Now();
        await using (var transaction = await LockAsync(candidate.ServiceRequestId, cancellationToken))
        {
            dispute = await db.ServicePaymentDisputes.Where(d => d.Id == candidate.Id).FirstAsync(cancellationToken);
            if (dispute is not { Status: ServiceDisputeStatus.AwaitingDecision, AiAssessedAt: null, HumanReviewRequestedAt: null })
                return false;

            var facts = new ServiceDisputeAiFacts(
                dispute.Reason, dispute.NoShow, dispute.SupplierRepliedAt is not null, disputeCase.RefundableCents, dispute.OpenedAt);
            var hold = ServiceDisputeAiRules.Hold(policy, assessment, facts, options.Value.DisputeClose, now);
            var valid = hold is not (ServiceDisputeAiHold.Unavailable or ServiceDisputeAiHold.Invalid);

            dispute.AiOutcome = valid ? assessment.Outcome : null;
            dispute.AiRefundCents = valid && assessment.Outcome == ServiceDisputeStatus.ResolvedForCustomer ? assessment.RefundCents : null;
            dispute.AiConfidence = valid ? assessment.Confidence : null;
            dispute.AiReasons = valid
                ? new ServiceDisputeAiReasons(
                    ServiceDisputeAiRules.CleanReasons(assessment.Reasons),
                    ServiceDisputeAiRules.CleanReasons(assessment.ReasonsEn ?? [])).Write()
                : null;
            dispute.AiReadJson = JsonSerializer.Serialize(disputeCase.Read());
            dispute.AiHold = hold;
            dispute.AiAssessedAt = now;
            dispute.AiAppliesAt = hold == ServiceDisputeAiHold.None
                ? ServiceDisputeAiRules.AppliesAt(now, dispute.OpenedAt, options.Value.DisputeAiReview, options.Value.DisputeClose)
                : null;
            dispute.UpdatedAt = now;

            await SaveAsync(cancellationToken);
            await CommitAsync(transaction, cancellationToken);
        }

        logger.LogInformation(
            "Dispute {DisputeId}: AI first pass {Outcome} at {Confidence}% ({Hold}); automatic at {AppliesAt}",
            dispute.Id, dispute.AiOutcome, dispute.AiConfidence, dispute.AiHold, dispute.AiAppliesAt);

        if (dispute.AiAppliesAt is not null)
        {
            await CompleteAsync(
                [new ServicePaymentNotice(ServicePaymentNoticeKind.DisputeAiDecision, dispute.ServiceRequestPaymentId, DisputeId: dispute.Id)],
                CancellationToken.None);
        }

        return true;
    }

    private async Task<ServiceDisputeCase> BuildDisputeCaseAsync(ServicePaymentDispute dispute, CancellationToken cancellationToken)
    {
        var request = await db.ServiceRequests
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.Id == dispute.ServiceRequestId)
            .Select(r => new
            {
                r.Category,
                r.ChecklistJson,
                r.WorkPhotosJson,
                r.CompletionNotes,
                r.ScheduledStartUtc,
                r.ScheduledEndUtc,
                r.StartedAt,
                r.CompletedAt,
            })
            .FirstOrDefaultAsync(cancellationToken);

        var payment = await db.ServiceRequestPayments
            .AsNoTracking()
            .Where(p => p.Id == dispute.ServiceRequestPaymentId)
            .Select(p => new
            {
                p.AmountCents,
                p.NetCents,
                p.CommissionAddedToPrice,
                p.Guaranteed,
                p.PrepaidAtAcceptance,
                p.RefundedCents,
                p.Currency,
            })
            .FirstAsync(cancellationToken);
        var refunds = await LoadRefundsAsync(dispute.ServiceRequestPaymentId, cancellationToken);
        var inProgress = (int)Math.Min(refunds.Where(IsInProgress).Sum(r => (long)r.AmountCents), int.MaxValue);
        var refundable = ServiceDisputeRules.RefundableToPayer(
            ServiceGuarantee.DisputeRefundBase(
                payment.AmountCents, payment.NetCents, payment.CommissionAddedToPrice, payment.Guaranteed && !payment.PrepaidAtAcceptance),
            payment.RefundedCents,
            inProgress);

        var photos = ServiceRequestJson.ReadPhotos(request?.WorkPhotosJson);
        var evidence = ServiceDisputeEvidence.Read(dispute.EvidenceJson);
        return new ServiceDisputeCase(
            request?.Category ?? string.Empty,
            WorkProofProfile.For(request?.Category)?.Kind,
            dispute.Reason,
            dispute.CustomerAsk,
            dispute.NoShow,
            dispute.CustomerText,
            dispute.SupplierReply,
            dispute.SupplierOffer,
            ServiceRequestJson.ReadChecklist(request?.ChecklistJson).Select(e => new ServiceDisputeChecklistFact(e.Label ?? e.Id, e.DoneAt)).ToList(),
            photos.Where(p => p.Phase == WorkPhotoPhase.Before).Select(p => p.UploadedAt).ToList(),
            photos.Where(p => p.Phase != WorkPhotoPhase.Before).Select(p => p.UploadedAt).ToList(),
            request?.CompletionNotes,
            request?.ScheduledStartUtc,
            request?.ScheduledEndUtc,
            request?.StartedAt,
            request?.CompletedAt,
            dispute.OpenedAt,
            evidence.Count(p => p.Side == ServiceDisputeParty.Payer),
            evidence.Count(p => p.Side == ServiceDisputeParty.Supplier),
            refundable,
            payment.Currency,
            dispute.RedoAnswer);
    }
}
