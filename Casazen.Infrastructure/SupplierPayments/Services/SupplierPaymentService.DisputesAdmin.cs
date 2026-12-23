using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.ServiceRequests;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Enums;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Email.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The platform admins' side of the disputes (SP-15c-c, decision VT-D16): the work queue, one dispute with the words of both parties, and the decision.
/// <c>AdminOnly</c> at the controller; every statement here is a read-only projection across the suppliers, on purpose, or is made under the payment lock.
/// </summary>
/// <remarks>
/// <para><b>The decision is one transaction under the payment lock</b> (the lock of the request, the one the release and the refunds take): it reads the
/// dispute and the payment again, checks that nothing changed, and writes the outcome. For the supplier the payment goes back to <c>Held</c>, due now. For
/// the customer the refund of the amount decided (1 to the price minus the commission minus what was refunded: <see cref="ServiceDisputeRules.RefundableToPayer"/>)
/// is <b>reserved in the same transaction</b>, so neither a release nor another refund can take its euros, and the payment stays <c>Disputed</c>; Stripe is asked
/// <i>after</i> the commit, with the idempotency key of the reserved row, and the payment leaves <c>Disputed</c> only when the refund has succeeded
/// (<see cref="SettleDecidedDisputeAsync"/>). For prepaid jobs the dispute may return the full amount, including the commission.</para>
/// <para><b>Idempotent, and a race is a 409.</b> The same decision on a decided dispute answers the same and does nothing (nothing is refunded twice, nothing
/// is penalized twice); a different decision, or one that lost the race to the payer's withdrawal, is 409 <c>service_dispute_state_changed</c>.</para>
/// </remarks>
public sealed partial class SupplierPaymentService
{
    private sealed record DisputeRow(
        Guid Id,
        Guid ServiceRequestId,
        Guid PaymentId,
        Guid SupplierOrgId,
        ServiceDisputeStatus Status,
        ServiceDisputeReason Reason,
        ServiceDisputeOpener OpenedBy,
        bool NoShow,
        DateTime OpenedAt,
        DateTime SupplierReplyDueAt,
        DateTime? SupplierRepliedAt,
        DateTime? DecisionDueAt,
        DateTime? ResolvedAt,
        int? DecidedRefundCents,
        DateTime? SettledAt,
        int AmountCents,
        int NetCents,
        bool CommissionAddedToPrice,
        bool Guaranteed,
        int RefundedCents,
        ServiceDisputeAsk? Ask = null,
        ServiceDisputeStatus? AiOutcome = null,
        int? AiRefundCents = null,
        int? AiConfidence = null,
        ServiceDisputeAiHold? AiHold = null,
        DateTime? AiAssessedAt = null,
        DateTime? AiAppliesAt = null,
        bool DecidedByAi = false,
        DateTime? HumanReviewRequestedAt = null,
        ServiceDisputeParty? HumanReviewRequestedBy = null);

    public async Task<(IReadOnlyList<AdminServiceDisputeSummary> Items, int TotalCount)> ListDisputesAsync(
        AdminServiceDisputeQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        IQueryable<ServicePaymentDispute> disputes = db.ServicePaymentDisputes.AsNoTracking();
        if (query.Status is { } status)
            disputes = disputes.Where(d => d.Status == status);
        if (query.SupplierOrgId is { } supplierOrgId)
            disputes = disputes.Where(d => d.SupplierOrgId == supplierOrgId);
        if (query.OpenOnly)
            disputes = disputes.Where(d => d.Status == ServiceDisputeStatus.AwaitingSupplier || d.Status == ServiceDisputeStatus.AwaitingDecision);
        disputes = query.View switch
        {
            AdminServiceDisputeView.ToDecide => ToDecide(disputes),
            AdminServiceDisputeView.Ai => DecidedByTheAi(disputes),
            AdminServiceDisputeView.AwaitingSupplier => disputes.Where(d => d.Status == ServiceDisputeStatus.AwaitingSupplier),
            _ => disputes,
        };

        var total = await disputes.CountAsync(cancellationToken);

        var ordered = query.OpenOnly
            ? disputes.OrderBy(d => d.OpenedAt).ThenBy(d => d.Id)
            : disputes.OrderByDescending(d => d.OpenedAt).ThenBy(d => d.Id);
        var rows = await ordered
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(d => new DisputeRow(
                d.Id,
                d.ServiceRequestId,
                d.ServiceRequestPaymentId,
                d.SupplierOrgId,
                d.Status,
                d.Reason,
                d.OpenedBy,
                d.NoShow,
                d.OpenedAt,
                d.SupplierReplyDueAt,
                d.SupplierRepliedAt,
                d.DecisionDueAt,
                d.ResolvedAt,
                d.DecidedRefundCents,
                d.SettledAt,
                d.ServiceRequestPayment.AmountCents,
                d.ServiceRequestPayment.NetCents,
                d.ServiceRequestPayment.CommissionAddedToPrice,
                d.ServiceRequestPayment.Guaranteed,
                d.ServiceRequestPayment.RefundedCents,
                d.CustomerAsk,
                d.AiOutcome,
                d.AiRefundCents,
                d.AiConfidence,
                d.AiHold,
                d.AiAssessedAt,
                d.AiAppliesAt,
                d.DecidedByAi,
                d.HumanReviewRequestedAt,
                d.HumanReviewRequestedBy))
            .ToListAsync(cancellationToken);

        var supplierIds = rows.Select(r => r.SupplierOrgId).Distinct().ToList();
        var names = await db.Orgs
            .AsNoTracking()
            .Where(o => supplierIds.Contains(o.Id))
            .Select(o => new { o.Id, o.DisplayName, o.Name })
            .ToListAsync(cancellationToken);

        var now = Now();
        var summaries = rows
            .Select(r =>
            {
                var org = names.FirstOrDefault(n => n.Id == r.SupplierOrgId);
                var name = org is null ? string.Empty : string.IsNullOrWhiteSpace(org.DisplayName) ? org.Name : org.DisplayName;
                return ToAdminSummary(r, name, ServiceDisputeRules.RefundableToPayer(ServiceGuarantee.DisputeRefundBase(r.AmountCents, r.NetCents, r.CommissionAddedToPrice, r.Guaranteed), r.RefundedCents, 0), now);
            })
            .ToList();
        return (await WithPartiesAsync(summaries, cancellationToken), total);
    }

    // The admin sees who paid and for which property, to recognise a case at a glance; names only, read by id across the orgs on purpose (AdminOnly).
    private async Task<IReadOnlyList<AdminServiceDisputeSummary>> WithPartiesAsync(
        IReadOnlyList<AdminServiceDisputeSummary> summaries,
        CancellationToken cancellationToken)
    {
        if (summaries.Count == 0)
            return summaries;

        var disputeIds = summaries.Select(s => s.Id).ToList();
        var payers = await db.ServicePaymentDisputes
            .AsNoTracking()
            .Where(d => disputeIds.Contains(d.Id))
            .Select(d => new { d.Id, d.ServiceRequestPayment.PayerKind, d.ServiceRequestPayment.PayerOrgId, d.ServiceRequestPayment.Currency })
            .ToListAsync(cancellationToken);

        var requestIds = summaries.Select(s => s.ServiceRequestId).Distinct().ToList();
        var places = await db.ServiceRequests
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => requestIds.Contains(r.Id))
            .Select(r => new { RequestId = r.Id, r.PropertyId, r.Location, r.ServiceNameSnapshot, r.Category })
            .ToListAsync(cancellationToken);
        var propertyIds = places.Where(p => p.PropertyId != null).Select(p => p.PropertyId!.Value).Distinct().ToList();
        var propertyNames = await db.Properties
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(p => propertyIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Name })
            .ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken);

        var payerOrgIds = payers.Where(p => p.PayerOrgId != null).Select(p => p.PayerOrgId!.Value).Distinct().ToList();
        var payerNames = await db.Orgs
            .AsNoTracking()
            .Where(o => payerOrgIds.Contains(o.Id))
            .Select(o => new { o.Id, o.DisplayName, o.Name })
            .ToListAsync(cancellationToken);

        return summaries
            .Select(s =>
            {
                var payer = payers.FirstOrDefault(p => p.Id == s.Id);
                var org = payer?.PayerOrgId is { } orgId ? payerNames.FirstOrDefault(n => n.Id == orgId) : null;
                var place = places.FirstOrDefault(p => p.RequestId == s.ServiceRequestId);
                return s with
                {
                    PropertyId = place?.PropertyId,
                    PropertyName = place?.PropertyId is { } propertyId ? propertyNames.GetValueOrDefault(propertyId) : null,
                    Location = place is { PropertyId: null } ? place.Location : null,
                    PayerKind = payer?.PayerKind ?? ServicePayerKind.Host,
                    PayerName = org is null ? null : string.IsNullOrWhiteSpace(org.DisplayName) ? org.Name : org.DisplayName,
                    Currency = (payer?.Currency ?? "eur").ToUpperInvariant(),
                    ServiceName = place?.ServiceNameSnapshot,
                    Category = place?.Category,
                    AutoRefundAt = ServiceDisputeRules.IsOpen(s.Status) ? s.OpenedAt + options.Value.DisputeClose : null,
                };
            })
            .ToList();
    }

    // "To decide" is what a person must decide now: a dispute still waiting for the supplier has its own tab, and a decision the AI will apply waits
    // in its own tab until it applies or a party asks for a person.
    private static IQueryable<ServicePaymentDispute> ToDecide(IQueryable<ServicePaymentDispute> disputes) =>
        disputes.Where(d => d.Status == ServiceDisputeStatus.AwaitingDecision && d.AiAppliesAt == null);

    private static IQueryable<ServicePaymentDispute> DecidedByTheAi(IQueryable<ServicePaymentDispute> disputes) =>
        disputes.Where(d => d.AiAppliesAt != null || d.DecidedByAi);

    public async Task<AdminServiceDisputeCounts> CountDisputesAsync(CancellationToken cancellationToken = default)
    {
        IQueryable<ServicePaymentDispute> disputes = db.ServicePaymentDisputes.AsNoTracking();
        return new AdminServiceDisputeCounts(
            await ToDecide(disputes).CountAsync(cancellationToken),
            await DecidedByTheAi(disputes).CountAsync(cancellationToken),
            await disputes.CountAsync(cancellationToken),
            await disputes.Where(d => d.Status == ServiceDisputeStatus.AwaitingSupplier).CountAsync(cancellationToken));
    }

    public async Task<AdminServiceDisputeDetail> GetDisputeAsync(Guid disputeId, CancellationToken cancellationToken = default)
    {
        db.ChangeTracker.Clear();
        return await AdminDetailAsync(disputeId, cancellationToken);
    }

    private async Task<AdminServiceDisputeDetail> AdminDetailAsync(Guid disputeId, CancellationToken cancellationToken)
    {
        var dispute = await db.ServicePaymentDisputes
            .AsNoTracking()
            .Where(d => d.Id == disputeId)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw ServiceDisputeErrors.DisputeNotFound();

        var payment = await db.ServicePaymentDisputes
            .AsNoTracking()
            .Where(d => d.Id == disputeId)
            .Select(d => new
            {
                d.ServiceRequestPayment.Status,
                d.ServiceRequestPayment.AmountCents,
                d.ServiceRequestPayment.ApplicationFeeCents,
                d.ServiceRequestPayment.NetCents,
                d.ServiceRequestPayment.CommissionAddedToPrice,
                d.ServiceRequestPayment.Guaranteed,
                d.ServiceRequestPayment.RefundedCents,
            })
            .FirstAsync(cancellationToken);

        var refunds = await LoadRefundsAsync(dispute.ServiceRequestPaymentId, cancellationToken);
        var inProgress = (int)Math.Min(refunds.Where(IsInProgress).Sum(r => (long)r.AmountCents), int.MaxValue);

        var request = await db.ServiceRequests
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.Id == dispute.ServiceRequestId)
            .Select(r => new
            {
                r.Status,
                r.ScheduledStartUtc,
                r.ScheduledEndUtc,
                r.ServiceNameSnapshot,
                r.Category,
                r.ChecklistJson,
                r.WorkPhotosJson,
                r.CompletionNotes,
                r.StartedAt,
                r.CompletedAt,
            })
            .FirstOrDefaultAsync(cancellationToken);

        var supplier = await ReadSupplierAsync(dispute.SupplierOrgId, cancellationToken);
        var row = new DisputeRow(
            dispute.Id,
            dispute.ServiceRequestId,
            dispute.ServiceRequestPaymentId,
            dispute.SupplierOrgId,
            dispute.Status,
            dispute.Reason,
            dispute.OpenedBy,
            dispute.NoShow,
            dispute.OpenedAt,
            dispute.SupplierReplyDueAt,
            dispute.SupplierRepliedAt,
            dispute.DecisionDueAt,
            dispute.ResolvedAt,
            dispute.DecidedRefundCents,
            dispute.SettledAt,
            payment.AmountCents,
            payment.NetCents,
            payment.CommissionAddedToPrice,
            payment.Guaranteed,
            payment.RefundedCents,
            dispute.CustomerAsk);

        var workProof = request is null
            ? null
            : WorkProofOf(request.Category, request.ChecklistJson, request.WorkPhotosJson, request.CompletionNotes, request.StartedAt, request.CompletedAt);

        var detail = new AdminServiceDisputeDetail(
            ToAdminSummary(row, supplier.Name, ServiceDisputeRules.RefundableToPayer(ServiceGuarantee.DisputeRefundBase(payment.AmountCents, payment.NetCents, payment.CommissionAddedToPrice, payment.Guaranteed), payment.RefundedCents, inProgress), Now()) with
            {
                Ai = AiViewOf(dispute),
            },
            payment.Status,
            payment.ApplicationFeeCents,
            !string.IsNullOrWhiteSpace(request?.ServiceNameSnapshot)
                ? request.ServiceNameSnapshot
                : EmailTemplates.ServiceCategoryLabel(EmailTemplates.DefaultCulture, request?.Category ?? string.Empty),
            request?.Status ?? ServiceRequestStatus.Annullato,
            request?.ScheduledEndUtc,
            dispute.CustomerText,
            dispute.SupplierReply,
            dispute.AdminNote,
            dispute.ResolvedByUserId,
            request?.Category,
            dispute.SupplierOffer,
            ServiceDisputeEvidence.Read(dispute.EvidenceJson),
            workProof,
            dispute.RedoAnswer,
            dispute.RedoAnsweredAt,
            request?.ScheduledStartUtc);
        return detail with
        {
            Summary = (await WithPartiesAsync([detail.Summary], cancellationToken))[0],
            ResolvedByName = await StaffNameAsync(dispute.ResolvedByUserId, cancellationToken),
        };
    }

    private async Task<string?> StaffNameAsync(string? userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(userId))
            return null;

        var person = await db.Users
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.FirstName, u.LastName })
            .FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(person?.FirstName))
            return null;

        var last = person.LastName?.Trim();
        return string.IsNullOrEmpty(last) ? person.FirstName.Trim() : $"{person.FirstName.Trim()} {char.ToUpperInvariant(last[0])}.";
    }

    private static AdminServiceDisputeSummary ToAdminSummary(DisputeRow r, string supplierName, int refundableCents, DateTime now) => new(
        r.Id,
        r.ServiceRequestId,
        r.PaymentId,
        r.SupplierOrgId,
        supplierName,
        r.Status,
        r.Reason,
        r.OpenedBy,
        r.NoShow,
        r.OpenedAt,
        r.SupplierReplyDueAt,
        r.SupplierRepliedAt,
        r.DecisionDueAt,
        Overdue: r.Status == ServiceDisputeStatus.AwaitingDecision && r.DecisionDueAt is { } due && now >= due,
        r.ResolvedAt,
        r.AmountCents,
        r.NetCents,
        r.RefundedCents,
        refundableCents,
        r.DecidedRefundCents,
        Settled: r.Status == ServiceDisputeStatus.ResolvedForCustomer && r.SettledAt is not null,
        r.Guaranteed,
        r.Ask,
        r.AiAssessedAt is null && r.HumanReviewRequestedAt is null
            ? null
            : new ServiceDisputeAiView(
                r.AiOutcome,
                r.AiRefundCents,
                r.AiConfidence,
                [],
                [],
                r.AiHold,
                r.AiAssessedAt,
                r.AiAppliesAt,
                r.DecidedByAi,
                r.HumanReviewRequestedAt,
                r.HumanReviewRequestedBy));

    public async Task<AdminServiceDisputeDetail> ResolveDisputeAsync(
        Guid disputeId,
        ResolveServiceDisputeRequest request,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorUserId);

        if (!ServiceDisputeRules.TryParseOutcome(request.Outcome, out var outcome))
            throw ServiceDisputeErrors.OutcomeNotValid();
        if (outcome == ServiceDisputeStatus.ResolvedForSupplier && request.RefundCents is not null)
            throw ServiceDisputeErrors.InvalidFields(ServiceDisputeLimits.RefundField);

        var note = ServiceDisputeRules.NormalizeText(request.Note, required: false, ServiceDisputeLimits.NoteField);

        var key = await db.ServicePaymentDisputes
            .AsNoTracking()
            .Where(d => d.Id == disputeId)
            .Select(d => new { d.ServiceRequestId })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw ServiceDisputeErrors.DisputeNotFound();

        db.ChangeTracker.Clear();
        ServiceRequestPaymentRefund? reserved = null;
        ServicePaymentDispute dispute;
        var now = Now();
        await using (var transaction = await LockAsync(key.ServiceRequestId, cancellationToken))
        {
            dispute = await db.ServicePaymentDisputes.Where(d => d.Id == disputeId).FirstOrDefaultAsync(cancellationToken)
                      ?? throw ServiceDisputeErrors.DisputeNotFound();

            if (ServiceDisputeRules.IsResolved(dispute.Status))
            {
                if (dispute.Status == outcome && SameDecision(dispute, request))
                    return await AdminDetailAsync(dispute.Id, cancellationToken);

                throw ServiceDisputeErrors.DisputeChanged();
            }

            if (!ServiceDisputeRules.CanResolve(dispute.Status))
                throw ServiceDisputeErrors.SupplierStillHasTime(dispute.SupplierReplyDueAt);

            var payment = await LoadPaymentAsync(dispute.ServiceRequestPaymentId, cancellationToken)
                          ?? throw ServiceDisputeErrors.DisputeNotFound();
            if (payment.FundsModel != ServiceFundsModel.PlatformHeld)
                throw ServiceDisputeErrors.PaymentNotDecidable();

            if (outcome == ServiceDisputeStatus.ResolvedForSupplier)
            {
                await ResumeSupplierPaymentAsync(payment, dispute, now, cancellationToken);
            }
            else
            {
                reserved = await DecideForCustomerAsync(payment, dispute, request.RefundCents, actorUserId, now, cancellationToken);
            }

            RecordResolution(dispute, outcome, actorUserId, note, now);

            await SaveAsync(cancellationToken);
            await CommitAsync(transaction, cancellationToken);
        }

        logger.LogWarning(
            "Dispute {DisputeId} of request {RequestId} decided by admin {ActorUserId}: {Outcome}, {RefundCents} cents to the payer",
            dispute.Id, dispute.ServiceRequestId, actorUserId, outcome, dispute.DecidedRefundCents ?? 0);

        await AfterResolutionAsync(dispute, outcome, reserved, now, cancellationToken);

        db.ChangeTracker.Clear();
        return await AdminDetailAsync(dispute.Id, cancellationToken);
    }

    private void RecordResolution(ServicePaymentDispute dispute, ServiceDisputeStatus outcome, string actorUserId, string? note, DateTime now)
    {
        dispute.Status = outcome;
        dispute.ResolvedAt = now;
        dispute.ResolvedByUserId = Truncate(actorUserId, 255);
        dispute.AdminNote = note;
        dispute.UpdatedAt = now;

        db.SupplierAdminAuditEntries.Add(new SupplierAdminAuditEntry
        {
            Action = SupplierAdminAuditAction.ServiceDisputeResolved,
            SupplierOrgId = dispute.SupplierOrgId,
            ActorUserId = Truncate(actorUserId, 200)!,
            OccurredAt = now,
            Reason = Truncate(
                $"dispute {dispute.Id:D} {(outcome == ServiceDisputeStatus.ResolvedForSupplier ? "for_supplier" : "for_customer")} refund {dispute.DecidedRefundCents ?? 0} cents",
                500),
        });
    }

    private async Task AfterResolutionAsync(
        ServicePaymentDispute dispute,
        ServiceDisputeStatus outcome,
        ServiceRequestPaymentRefund? reserved,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (reserved is not null)
        {
            try
            {
                await SubmitRefundAsync(reserved.Id, resubmission: false, throwOnTransient: false, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                db.ChangeTracker.Clear();
                logger.LogError(
                    ex, "The refund {RefundId} decided by dispute {DisputeId} could not be sent now; the sync job sends it again", reserved.Id, dispute.Id);
            }
        }

        await CompleteAsync(
            [new ServicePaymentNotice(ServicePaymentNoticeKind.DisputeResolved, dispute.ServiceRequestPaymentId, DisputeId: dispute.Id)],
            CancellationToken.None);
        await RecordPenaltyAsync(dispute, outcome, now);
    }

    private static bool SameDecision(ServicePaymentDispute dispute, ResolveServiceDisputeRequest request) =>
        dispute.Status != ServiceDisputeStatus.ResolvedForCustomer
        || request.RefundCents is null
        || request.RefundCents == dispute.DecidedRefundCents;

    /// <summary>
    /// The supplier was at fault: reserves, under the lock the caller holds, the refund of the amount decided — at most the price minus the commission
    /// minus what was refunded and what is being refunded — and records how much the payment must have given back for the decision to be done. The
    /// payment stays <see cref="ServicePaymentStatus.Disputed"/>. Returns the pending refund (the caller asks Stripe for it after the commit), or
    /// <c>null</c> when nothing is left to give back (the decision stands, the supplier is penalized all the same).
    /// </summary>
    private async Task<ServiceRequestPaymentRefund?> DecideForCustomerAsync(
        ServiceRequestPayment payment,
        ServicePaymentDispute dispute,
        int? requestedCents,
        string actorUserId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (payment.Status is not (ServicePaymentStatus.Disputed or ServicePaymentStatus.PartiallyRefunded or ServicePaymentStatus.Refunded))
        {
            logger.LogError(
                "Dispute {DisputeId}: payment {PaymentId} is {Status}, not a state a decision can be made on. An admin has to look at it",
                dispute.Id, payment.Id, payment.Status);
            throw ServiceDisputeErrors.PaymentNotDecidable();
        }

        var refunds = await LoadRefundsAsync(payment.Id, cancellationToken);
        var refunded = (int)Math.Min(refunds.Where(r => r.Status == ServicePaymentRefundStatus.Succeeded).Sum(r => (long)r.AmountCents), int.MaxValue);
        var inProgress = (int)Math.Min(refunds.Where(IsInProgress).Sum(r => (long)r.AmountCents), int.MaxValue);

        var refundableBase = ServiceGuarantee.DisputeRefundBase(payment.AmountCents, payment.NetCents, payment.CommissionAddedToPrice, payment.Guaranteed);
        var decision = ServiceDisputeRules.DecideRefund(requestedCents, ServiceDisputeRules.RefundableToPayer(refundableBase, refunded, inProgress));
        switch (decision.Kind)
        {
            case DisputeRefundKind.Invalid:
                throw ServiceDisputeErrors.RefundAmountInvalid();
            case DisputeRefundKind.Exceeds:
                throw ServiceDisputeErrors.RefundAmountExceeds(decision.AmountCents);
        }

        var amount = decision.Kind == DisputeRefundKind.Refund ? decision.AmountCents : 0;
        dispute.DecidedRefundCents = amount;
        dispute.RefundTargetCents = ServiceDisputeRules.RefundTarget(refunded, inProgress, amount);
        if (dispute.NoShow && dispute.RefundTargetCents >= refundableBase)
            await CloseDisputedJobAsync(payment.ServiceRequestId, now, cancellationToken);

        if (amount == 0 && payment.Status != ServicePaymentStatus.Disputed)
            dispute.SettledAt = now;

        if (amount == 0)
            return null;

        var reservation = ReserveHeld(
            payment, refunds, amount, $"dispute:{dispute.Id:D}", ServicePaymentRefundOrigin.System, actorUserId, now, keepCommission: true);
        db.ServiceRequestPaymentRefunds.Add(reservation);
        return reservation;
    }

    private async Task RecordPenaltyAsync(ServicePaymentDispute dispute, ServiceDisputeStatus outcome, DateTime at)
    {
        if (ServiceDisputeRules.PenaltyFor(outcome, dispute.NoShow) is not { } kind)
            return;

        if (penalties is null)
        {
            logger.LogInformation(
                "Dispute {DisputeId}: supplier {SupplierOrgId} lost it ({Kind}); the dispute row is the record",
                dispute.Id, dispute.SupplierOrgId, kind);
            return;
        }

        try
        {
            await penalties.RecordAsync(
                new SupplierDisputePenalty(dispute.SupplierOrgId, dispute.Id, dispute.ServiceRequestId, kind, at), CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(
                ex, "The penalty ({Kind}) of dispute {DisputeId} could not be recorded; it can be rebuilt from the dispute", kind, dispute.Id);
        }
    }
}
