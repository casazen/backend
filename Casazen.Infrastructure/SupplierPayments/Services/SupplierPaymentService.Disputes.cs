using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Services;
using Casazen.Core.Features;
using Casazen.Core.ServiceRequests;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Enums;
using Casazen.Core.Suppliers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The complaint about a job paid through CasaZen (SP-15c-c, <see cref="IServiceDisputeService"/>): the payer reports a problem, the money CasaZen
/// holds stops, the supplier replies, the payer may take the complaint back. The decision of the admins is in <c>.DisputesAdmin.cs</c>, the job in
/// <c>.DisputesJobs.cs</c>, the e-mails in <c>.DisputesNotices.cs</c>.
/// </summary>
/// <remarks>
/// <para><b>The complaint stops the money by the status, under the lock.</b> Opening takes the payment lock of the request (the one the release and the
/// refunds take), reads the payment again, checks the window (<see cref="ServiceDisputeRules.CanReport"/>) and, in the same transaction, writes the dispute
/// and moves the payment <see cref="ServicePaymentStatus.Held"/> → <see cref="ServicePaymentStatus.Disputed"/>. The release decides from the status
/// (<see cref="HeldPaymentRules.Release"/> refuses anything but <c>Held</c> and <c>TransferFailed</c>), so whichever takes the lock first wins: a release
/// that was first makes the complaint a 422 <c>service_dispute_window_closed</c>, a complaint that was first makes the release wait. Nothing is sent to
/// Stripe by a complaint, a reply or a withdrawal.</para>
/// <para><b>Idempotent.</b> A second complaint on the same payment is the same dispute and writes nothing; the same reply twice is one reply; a
/// withdrawal of a withdrawn complaint answers the same. Every state change is made under the lock on the dispute read again after it.</para>
/// <para><b>No words in a log.</b> The texts of the parties are encrypted at rest and returned only to the audience the view was made for; logs carry ids
/// and codes only.</para>
/// </remarks>
public sealed partial class SupplierPaymentService
{
    private sealed record DisputeOpening(
        Guid RequestId,
        ServiceDisputeOpener OpenedBy,
        ServiceDisputeReason Reason,
        string? Text,
        Guid? ActorOrgId,
        string? ActorUserId,
        bool BySystem,
        ServiceDisputeAsk? Ask = null);

    private sealed record DisputeRef(Guid Id, Guid ServiceRequestId);

    public async Task<ServiceDisputePayerView> OpenDisputeAsync(OpenServiceDisputeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.OpenedBy == ServiceDisputeOpener.System)
            throw new ArgumentException("The complaint of a no-show is opened by the job, not through this call.", nameof(request));

        if (!Enum.IsDefined(request.Reason))
            throw ServiceDisputeErrors.InvalidFields(ServiceDisputeLimits.ReasonField);

        var text = ServiceDisputeRules.NormalizeText(
            request.Text, required: request.Reason == ServiceDisputeReason.Other, ServiceDisputeLimits.TextField);

        if (request.Ask is { } ask && !Enum.IsDefined(ask))
            throw ServiceDisputeErrors.InvalidFields(ServiceDisputeLimits.AskField);

        var opened = await OpenCoreAsync(
            new DisputeOpening(
                request.ServiceRequestId,
                request.OpenedBy,
                request.Reason,
                text,
                request.ActorOrgId,
                request.ActorUserId,
                BySystem: false,
                Ask: EvidenceOn ? request.Ask : null),
            cancellationToken);
        return await PayerViewAsync(opened!, cancellationToken);
    }

    /// <summary>
    /// Opens the complaint under the lock, or answers the one that is open. For the job (<see cref="DisputeOpening.BySystem"/>) it opens only the
    /// no-show whose time has come and answers <c>null</c> for everything else instead of refusing it: a job has nobody to tell.
    /// </summary>
    private async Task<ServicePaymentDispute?> OpenCoreAsync(DisputeOpening opening, CancellationToken cancellationToken)
    {
        var latest = await FindLatestHeldAsync(opening.RequestId, cancellationToken);
        if (latest is not { } known || known.Status == ServicePaymentStatus.Canceled)
            return opening.BySystem ? null : throw ServiceDisputeErrors.CannotReport();

        db.ChangeTracker.Clear();
        ServicePaymentDispute dispute;
        await using (var transaction = await LockAsync(opening.RequestId, cancellationToken))
        {
            var payment = await LoadPaymentAsync(known.Id, cancellationToken);
            if (payment is not { FundsModel: ServiceFundsModel.PlatformHeld })
                return opening.BySystem ? null : throw ServiceDisputeErrors.CannotReport();

            EnsureOwnPayment(payment, opening.OpenedBy, opening.ActorOrgId);

            var existing = await OpenDisputeOfAsync(payment.Id, cancellationToken);
            var facts = await ReportFactsAsync(payment, existing is not null, cancellationToken);
            var now = Now();

            switch (ServiceDisputeRules.CanReport(facts, now))
            {
                case DisputeReportVerdict.AlreadyOpen:
                    return opening.BySystem ? null : existing;

                case DisputeReportVerdict.AllowedNoShow:
                    if (opening.BySystem
                        && (facts.ScheduledEndUtc is not { } end || now < ServiceDisputeRules.NoShowOpensAt(end, options.Value.DisputeNoShow)))
                    {
                        return null;
                    }

                    break;

                case DisputeReportVerdict.Allowed:
                    if (opening.BySystem)
                        return null;

                    break;

                case DisputeReportVerdict.WindowClosed:
                    return opening.BySystem
                        ? null
                        : throw ServiceDisputeErrors.ReportWindowClosed(payment.ReleaseConfirmedAt ?? payment.ReleasedAt ?? payment.ReleaseAt);

                case DisputeReportVerdict.TooEarly:
                    return opening.BySystem ? null : throw ServiceDisputeErrors.ReportTooEarly();

                default:
                    return opening.BySystem ? null : throw ServiceDisputeErrors.CannotReport();
            }

            dispute = new ServicePaymentDispute
            {
                ServiceRequestPaymentId = payment.Id,
                ServiceRequestId = payment.ServiceRequestId,
                SupplierOrgId = payment.SupplierOrgId,
                Status = ServiceDisputeStatus.AwaitingSupplier,
                Reason = opening.Reason,
                OpenedBy = opening.OpenedBy,
                OpenedByUserId = Truncate(opening.ActorUserId, 255),
                NoShow = facts.RequestStatus is not (ServiceRequestStatus.Completato or ServiceRequestStatus.Pagato),
                CustomerText = opening.Text,
                CustomerAsk = opening.Ask,
                OpenedAt = now,
                SupplierReplyDueAt = ServiceDisputeRules.SupplierReplyDueAt(now, options.Value.DisputeSupplierReply),
                UpdatedAt = now,
            };
            db.ServicePaymentDisputes.Add(dispute);

            payment.Status = ServicePaymentStatus.Disputed;
            payment.UpdatedAt = now;

            await SaveAsync(cancellationToken);
            await CommitAsync(transaction, cancellationToken);
        }

        logger.LogInformation(
            "Dispute {DisputeId} opened on payment {PaymentId} of request {RequestId} by {OpenedBy} ({Reason}, no-show {NoShow})",
            dispute.Id, dispute.ServiceRequestPaymentId, dispute.ServiceRequestId, dispute.OpenedBy, dispute.Reason, dispute.NoShow);

        await CompleteAsync(
            [new ServicePaymentNotice(ServicePaymentNoticeKind.DisputeOpened, dispute.ServiceRequestPaymentId, DisputeId: dispute.Id)],
            CancellationToken.None);
        return dispute;
    }

    private static void EnsureOwnPayment(ServiceRequestPayment payment, ServiceDisputeOpener party, Guid? hostOrgId)
    {
        var own = party switch
        {
            ServiceDisputeOpener.Customer => payment.PayerKind == ServicePayerKind.Private && payment.PayerOrgId is null,
            ServiceDisputeOpener.Host => payment.PayerKind == ServicePayerKind.Host && payment.PayerOrgId is { } payer && payer == hostOrgId,
            _ => true,
        };

        if (!own)
            throw ServiceDisputeErrors.DisputeNotFound();
    }

    private async Task<DisputeReportFacts> ReportFactsAsync(ServiceRequestPayment payment, bool hasOpenDispute, CancellationToken cancellationToken)
    {
        var request = await db.ServiceRequests
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.Id == payment.ServiceRequestId)
            .Select(r => new { r.Status, r.ScheduledEndUtc })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw ServiceDisputeErrors.CannotReport();

        return new DisputeReportFacts(
            payment.Status, payment.ReleaseAt, payment.ReleaseConfirmedAt, request.Status, request.ScheduledEndUtc, hasOpenDispute);
    }

    private async Task<ServicePaymentDispute?> OpenDisputeOfAsync(Guid paymentId, CancellationToken cancellationToken) =>
        await db.ServicePaymentDisputes
            .Where(d => d.ServiceRequestPaymentId == paymentId
                        && (d.Status == ServiceDisputeStatus.AwaitingSupplier || d.Status == ServiceDisputeStatus.AwaitingDecision))
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<ServicePaymentDispute?> LatestDisputeOfAsync(Guid paymentId, CancellationToken cancellationToken) =>
        await db.ServicePaymentDisputes
            .Where(d => d.ServiceRequestPaymentId == paymentId)
            .OrderByDescending(d => d.OpenedAt)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<ServiceDisputePayerView> WithdrawDisputeAsync(
        Guid serviceRequestId,
        ServiceDisputeOpener party,
        Guid? hostOrgId,
        CancellationToken cancellationToken = default)
    {
        if (party == ServiceDisputeOpener.System)
            throw new ArgumentException("Only the payer takes a complaint back.", nameof(party));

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

            EnsureOwnPayment(payment, party, hostOrgId);

            dispute = await LatestDisputeOfAsync(payment.Id, cancellationToken) ?? throw ServiceDisputeErrors.DisputeNotFound();
            if (dispute.Status == ServiceDisputeStatus.Withdrawn)
                return await PayerViewAsync(dispute, cancellationToken);

            if (!ServiceDisputeRules.CanWithdraw(dispute.Status))
                throw ServiceDisputeErrors.DisputeNotOpen();

            var now = Now();
            await ResumeSupplierPaymentAsync(payment, dispute, now, cancellationToken);
            dispute.Status = ServiceDisputeStatus.Withdrawn;
            dispute.ResolvedAt = now;
            dispute.UpdatedAt = now;

            await SaveAsync(cancellationToken);
            await CommitAsync(transaction, cancellationToken);
        }

        logger.LogInformation(
            "Dispute {DisputeId} of request {RequestId} was withdrawn by the payer", dispute.Id, dispute.ServiceRequestId);

        await CompleteAsync(
            [new ServicePaymentNotice(ServicePaymentNoticeKind.DisputeWithdrawn, dispute.ServiceRequestPaymentId, DisputeId: dispute.Id)],
            CancellationToken.None);
        return await PayerViewAsync(dispute, cancellationToken);
    }

    private async Task ResumeSupplierPaymentAsync(ServiceRequestPayment payment, ServicePaymentDispute dispute, DateTime now, CancellationToken cancellationToken)
    {
        switch (payment.Status)
        {
            case ServicePaymentStatus.Disputed:
                payment.Status = ServicePaymentStatus.Held;
                payment.ReleaseAt = now;
                payment.UpdatedAt = now;
                break;

            case ServicePaymentStatus.PartiallyRefunded or ServicePaymentStatus.Refunded:
                return;

            default:
                logger.LogError(
                    "Dispute {DisputeId}: payment {PaymentId} is {Status}, not a state a dispute can be closed in. An admin has to look at it",
                    dispute.Id, payment.Id, payment.Status);
                throw ServiceDisputeErrors.PaymentNotDecidable();
        }

        if (dispute.NoShow)
            await CompleteNoShowRequestAsync(payment, now, cancellationToken);
    }

    private async Task CompleteNoShowRequestAsync(ServiceRequestPayment payment, DateTime now, CancellationToken cancellationToken)
    {
        var request = await db.ServiceRequests
            .IgnoreQueryFilters()
            .Where(r => r.Id == payment.ServiceRequestId)
            .FirstOrDefaultAsync(cancellationToken);
        if (request is not { Status: ServiceRequestStatus.PresoInCarico or ServiceRequestStatus.InCorso })
            return;

        request.Status = ServiceRequestStatus.Completato;
        request.CompletedAt = now;
        // The request keeps the supplier's price: CasaZen's guarantee is in the payment, never in the job.
        request.FinalAmountCents ??= ServiceGuarantee.SupplierPriceCents(payment.AmountCents, payment.ApplicationFeeCents, payment.CommissionAddedToPrice);
        if (ServiceRequestJson.ReadPriceLines(request.PriceLinesJson).Count == 0)
            request.PriceLinesJson = SupplierPriceLinesJson(payment.LineItemsJson);

        request.UpdatedAt = now;

        recorder?.Record(
            DomainEventType.ServiceRequestCompleted,
            request.Id,
            ServiceRequestEventPayload.Of(request, ServiceRequestStatus.Completato),
            ServiceRequestEventPayload.KeyOf(ServiceRequestEventPayload.CompletedKeyPrefix, request.Id),
            request.OrgId);
    }

    private static string SupplierPriceLinesJson(string? paymentLinesJson) =>
        ServiceRequestJson.Serialize(
            ServiceRequestJson.ReadPriceLines(paymentLinesJson).Where(line => line.Kind != ServiceRequestPriceLineKinds.PlatformFee));

    public Task<ServiceDisputeSupplierView> ReplyToDisputeAsync(
        Guid serviceRequestId,
        Guid supplierOrgId,
        string? text,
        CancellationToken cancellationToken = default) =>
        ReplyToDisputeAsync(serviceRequestId, supplierOrgId, text, ServiceDisputeSupplierOffer.None, cancellationToken);

    public async Task<ServiceDisputeSupplierView> ReplyToDisputeAsync(
        Guid serviceRequestId,
        Guid supplierOrgId,
        string? text,
        ServiceDisputeSupplierOffer offer,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(offer))
            throw ServiceDisputeErrors.InvalidFields(ServiceDisputeLimits.OfferField);

        if (!EvidenceOn)
            offer = ServiceDisputeSupplierOffer.None;

        // "I come back to fix it today" is a whole answer on its own; any other reply needs the supplier's words.
        var reply = ServiceDisputeRules.NormalizeText(text, required: offer == ServiceDisputeSupplierOffer.None, ServiceDisputeLimits.TextField);

        var latest = await FindLatestHeldAsync(serviceRequestId, cancellationToken);
        if (latest is not { } known)
            throw ServiceDisputeErrors.DisputeNotFound();

        db.ChangeTracker.Clear();
        ServicePaymentDispute dispute;
        var reachedAdmins = false;
        await using (var transaction = await LockAsync(serviceRequestId, cancellationToken))
        {
            var payment = await LoadPaymentAsync(known.Id, cancellationToken);
            if (payment is not { FundsModel: ServiceFundsModel.PlatformHeld } || payment.SupplierOrgId != supplierOrgId)
                throw ServiceDisputeErrors.DisputeNotFound();

            dispute = await LatestDisputeOfAsync(payment.Id, cancellationToken) ?? throw ServiceDisputeErrors.DisputeNotFound();

            if (dispute.SupplierRepliedAt is not null
                && string.Equals(dispute.SupplierReply, reply, StringComparison.Ordinal)
                && dispute.SupplierOffer == offer)
            {
                return await SupplierViewAsync(dispute, cancellationToken);
            }

            if (!ServiceDisputeRules.IsOpen(dispute.Status))
                throw ServiceDisputeErrors.DisputeNotOpen();

            if (!ServiceDisputeRules.CanReply(dispute.Status, alreadyReplied: dispute.SupplierRepliedAt is not null))
                throw ServiceDisputeErrors.ReplyAlreadyGiven();

            var now = Now();
            dispute.SupplierReply = reply;
            dispute.SupplierOffer = offer;
            dispute.SupplierRepliedAt = now;
            dispute.UpdatedAt = now;
            if (dispute.Status == ServiceDisputeStatus.AwaitingSupplier)
            {
                dispute.Status = ServiceDisputeStatus.AwaitingDecision;
                dispute.DecisionDueAt = ServiceDisputeRules.DecisionDueAt(now, options.Value.DisputeDecisionTarget);
                reachedAdmins = true;
            }

            await SaveAsync(cancellationToken);
            await CommitAsync(transaction, cancellationToken);
        }

        logger.LogInformation(
            "Dispute {DisputeId} of request {RequestId}: the supplier replied (the admins are told: {ReachedAdmins})",
            dispute.Id, dispute.ServiceRequestId, reachedAdmins);

        var notices = new List<ServicePaymentNotice>
        {
            new(ServicePaymentNoticeKind.DisputeReplied, dispute.ServiceRequestPaymentId, DisputeId: dispute.Id),
        };
        if (reachedAdmins)
        {
            notices.Add(new ServicePaymentNotice(
                ServicePaymentNoticeKind.DisputeAdminAlert, dispute.ServiceRequestPaymentId, Detail: DisputeAlertCodes.Replied, DisputeId: dispute.Id));
        }

        await CompleteAsync(notices, CancellationToken.None);
        return await SupplierViewAsync(dispute, cancellationToken);
    }

    /// <summary>
    /// Called with the payment locked and its refunds just recorded (<c>ApplyRefundSnapshotsAsync</c>): when a dispute was decided for the customer
    /// and the payment has now given back everything the decision asked for, the decision is done. What the supplier is still owed (the price minus the
    /// commission minus the refund) is due now and the funds job pays it; if nothing is left, the payment already ended as <c>PartiallyRefunded</c>.
    /// The refund and the release never share the same euros: the payment left <c>Disputed</c> only now.
    /// </summary>
    private async Task SettleDecidedDisputeAsync(ServiceRequestPayment payment, DateTime now, CancellationToken cancellationToken)
    {
        if (payment.FundsModel != ServiceFundsModel.PlatformHeld)
            return;

        var dispute = await db.ServicePaymentDisputes
            .Where(d => d.ServiceRequestPaymentId == payment.Id
                        && d.Status == ServiceDisputeStatus.ResolvedForCustomer
                        && d.SettledAt == null)
            .FirstOrDefaultAsync(cancellationToken);
        if (dispute?.RefundTargetCents is not { } target || !ServiceDisputeRules.RefundDone(payment.RefundedCents, target))
            return;

        dispute.SettledAt = now;
        dispute.UpdatedAt = now;

        if (payment.Status == ServicePaymentStatus.Disputed)
        {
            payment.Status = ServicePaymentStatus.Held;
            payment.ReleaseAt = now;
            payment.UpdatedAt = now;
        }

        logger.LogInformation(
            "Dispute {DisputeId}: the refund it decided is done, payment {PaymentId} is {Status}", dispute.Id, payment.Id, payment.Status);
    }

    public async Task<ServiceDisputePayerView?> FindDisputeForPayerAsync(Guid serviceRequestId, CancellationToken cancellationToken = default)
    {
        var dispute = await db.ServicePaymentDisputes
            .AsNoTracking()
            .Where(d => d.ServiceRequestId == serviceRequestId)
            .OrderByDescending(d => d.OpenedAt)
            .FirstOrDefaultAsync(cancellationToken);
        return dispute is null ? null : await PayerViewAsync(dispute, cancellationToken);
    }

    public async Task<ServicePaymentHostView?> FindPaymentForHostAsync(Guid serviceRequestId, Guid hostOrgId, CancellationToken cancellationToken = default)
    {
        var payment = await HostPaymentAsync(serviceRequestId, hostOrgId, cancellationToken);
        if (payment is null)
            return null;

        var held = payment.FundsModel == ServiceFundsModel.PlatformHeld;
        var canReport = false;
        var canConfirm = false;
        if (held)
        {
            var open = await db.ServicePaymentDisputes
                .AsNoTracking()
                .Where(d => d.ServiceRequestPaymentId == payment.Id
                            && (d.Status == ServiceDisputeStatus.AwaitingSupplier || d.Status == ServiceDisputeStatus.AwaitingDecision))
                .AnyAsync(cancellationToken);
            var facts = await ReportFactsAsync(payment, open, cancellationToken);
            canReport = ServiceDisputeRules.CanReport(facts, Now()) is DisputeReportVerdict.Allowed or DisputeReportVerdict.AllowedNoShow;
            canConfirm = !open && (!payment.PrepaidAtAcceptance || payment.ReleaseAt <= Now())
                         && payment.ReleaseConfirmedAt is null
                         && payment.Status is ServicePaymentStatus.Held or ServicePaymentStatus.TransferFailed
                         && HeldPaymentRules.ReleasableCents(payment.NetCents, SupplierRefundShare(payment, payment.RefundedCents), 0) > 0;
        }

        return new ServicePaymentHostView(
            payment.Status,
            held,
            payment.Guaranteed,
            payment.AmountCents,
            payment.Guaranteed ? payment.ApplicationFeeCents : 0,
            payment.RefundedCents,
            held && payment.Status is ServicePaymentStatus.Held or ServicePaymentStatus.TransferFailed ? payment.ReleaseAt : null,
            canConfirm,
            canReport,
            payment.Currency.ToUpperInvariant(),
            await HostStripeHistoryAsync(payment, cancellationToken));
    }

    private Task<ServiceRequestPayment?> HostPaymentAsync(Guid serviceRequestId, Guid hostOrgId, CancellationToken cancellationToken) =>
        db.ServiceRequestPayments
            .AsNoTracking()
            .Where(p => p.ServiceRequestId == serviceRequestId
                        && p.PayerKind == ServicePayerKind.Host
                        && p.PayerOrgId == hostOrgId
                        && p.Status != ServicePaymentStatus.Canceled)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<HostStripeHistory?> HostStripeHistoryAsync(ServiceRequestPayment payment, CancellationToken cancellationToken)
    {
        if (payment.PaidVia != ServicePaymentChannel.Stripe || (payment.CapturedAt ?? payment.PaidAt) is not { } paidAt)
            return null;

        var billing = ServiceBilling.Read(payment.BillingJson);
        var invoice = billing?.Sale is { Number: not null, Invoice: { Length: > 0 } id } sale
            ? new HostServiceDocument(id, sale.Number, sale.IssuedAt) : null;
        var refunds = await db.ServiceRequestPaymentRefunds.AsNoTracking()
            .Where(r => r.ServiceRequestPaymentId == payment.Id)
            .OrderBy(r => r.Sequence)
            .Select(r => new { r.Id, r.StripeRefundId, r.Status, r.AmountCents, r.CreatedAt, r.CompletedAt })
            .ToListAsync(cancellationToken);

        return new HostStripeHistory(paidAt, payment.StripePaymentIntentId, payment.StripeChargeId, invoice,
            refunds.Select(r =>
            {
                HostServiceDocument? credit = null;
                if (r.Status == ServicePaymentRefundStatus.Succeeded && billing != null
                    && billing.Credits.TryGetValue(r.Id, out var creditId))
                {
                    var doc = billing.Documents.FirstOrDefault(d => d.Id == r.Id && d.Kind == "credit");
                    credit = new HostServiceDocument(creditId, doc?.Number, doc?.IssuedAt);
                }
                return new HostStripeRefund(r.StripeRefundId, r.AmountCents, r.Status.ToString(), r.CompletedAt ?? r.CreatedAt, credit);
            }).ToArray());
    }

    // Retrieve a fresh Stripe link only on demand. Never use a caller-supplied Stripe account or arbitrary document id.
    public async Task<string?> FindHostDocumentUrlAsync(Guid serviceRequestId, Guid hostOrgId, string reference, CancellationToken cancellationToken = default)
    {
        var payment = await HostPaymentAsync(serviceRequestId, hostOrgId, cancellationToken);
        if (payment is null || payment.PaidVia != ServicePaymentChannel.Stripe
            || string.IsNullOrWhiteSpace(Stripe.StripeConfiguration.ApiKey))
            return null;

        string? url;
        try
        {
            if (payment.StripeChargeId is { Length: > 0 } chargeId && reference == chargeId)
            {
                var direct = payment.FundsModel == ServiceFundsModel.DirectCharge;
                if (direct && string.IsNullOrWhiteSpace(payment.ConnectedAccountId))
                    return null;
                var charge = await new Stripe.ChargeService().GetAsync(chargeId, null,
                    new Stripe.RequestOptions { StripeAccount = direct ? payment.ConnectedAccountId : null }, cancellationToken);
                return charge.Captured && charge.PaymentIntentId == payment.StripePaymentIntentId
                    && charge.Amount == payment.AmountCents && string.Equals(charge.Currency, payment.Currency, StringComparison.OrdinalIgnoreCase)
                    ? StripeUrl(charge.ReceiptUrl) : null;
            }

            if (ServiceBilling.Read(payment.BillingJson) is not { } billing
                || billing.Sale is not { Account: { Length: > 0 } account, Invoice: { Length: > 0 } invoiceId, Number: not null })
                return null;
            var options = new Stripe.RequestOptions { StripeAccount = account };
            if (reference == invoiceId)
            {
                var invoice = await new Stripe.InvoiceService().GetAsync(invoiceId, requestOptions: options, cancellationToken: cancellationToken);
                if (invoice.CustomerId != billing.Sale.Customer || invoice.Number != billing.Sale.Number)
                    return null;
                url = invoice.InvoicePdf;
            }
            else
            {
                var creditId = billing.Credits.Values.FirstOrDefault(id => id == reference);
                if (creditId is null)
                    return null;
                var credit = await new Stripe.CreditNoteService().GetAsync(creditId, requestOptions: options, cancellationToken: cancellationToken);
                if (credit.InvoiceId != invoiceId || credit.Status != "issued")
                    return null;
                url = credit.Pdf;
            }
        }
        catch (Exception ex) when (ex is Stripe.StripeException or HttpRequestException)
        {
            logger.LogWarning("Stripe document unavailable for service request {RequestId}", serviceRequestId);
            return null;
        }

        return StripeUrl(url);
    }

    private static string? StripeUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.EndsWith(".stripe.com", StringComparison.OrdinalIgnoreCase) ? url : null;

    public async Task<ServiceDisputeSupplierView?> FindDisputeForSupplierAsync(
        Guid serviceRequestId,
        Guid supplierOrgId,
        CancellationToken cancellationToken = default)
    {
        var dispute = await db.ServicePaymentDisputes
            .AsNoTracking()
            .Where(d => d.ServiceRequestId == serviceRequestId && d.SupplierOrgId == supplierOrgId)
            .OrderByDescending(d => d.OpenedAt)
            .FirstOrDefaultAsync(cancellationToken);
        return dispute is null ? null : await SupplierViewAsync(dispute, cancellationToken);
    }

    public async Task<ServiceDisputePayerView> AnswerRedoAsync(
        Guid serviceRequestId,
        ServiceDisputeOpener party,
        Guid? hostOrgId,
        bool accept,
        CancellationToken cancellationToken = default)
    {
        if (party == ServiceDisputeOpener.System)
            throw new ArgumentException("Only the payer answers the supplier's offer.", nameof(party));

        var latest = await FindLatestHeldAsync(serviceRequestId, cancellationToken);
        if (latest is not { } known)
            throw ServiceDisputeErrors.DisputeNotFound();

        db.ChangeTracker.Clear();
        ServicePaymentDispute dispute;
        var answer = accept ? ServiceDisputeRedoAnswer.Accepted : ServiceDisputeRedoAnswer.Declined;
        await using (var transaction = await LockAsync(serviceRequestId, cancellationToken))
        {
            var payment = await LoadPaymentAsync(known.Id, cancellationToken);
            if (payment is not { FundsModel: ServiceFundsModel.PlatformHeld })
                throw ServiceDisputeErrors.DisputeNotFound();

            EnsureOwnPayment(payment, party, hostOrgId);

            dispute = await LatestDisputeOfAsync(payment.Id, cancellationToken) ?? throw ServiceDisputeErrors.DisputeNotFound();
            if (dispute.RedoAnswer == answer)
                return await PayerViewAsync(dispute, cancellationToken);

            if (!ServiceDisputeRules.IsOpen(dispute.Status))
                throw ServiceDisputeErrors.DisputeNotOpen();

            if (!ServiceDisputeRules.CanAnswerRedo(dispute.Status, dispute.SupplierOffer, dispute.RedoAnswer))
                throw ServiceDisputeErrors.RedoNotOfferedToAnswer();

            var now = Now();
            dispute.RedoAnswer = answer;
            dispute.RedoAnsweredAt = now;
            dispute.UpdatedAt = now;

            await SaveAsync(cancellationToken);
            await CommitAsync(transaction, cancellationToken);
        }

        logger.LogInformation("Dispute {DisputeId} of request {RequestId}: the payer answered the offer to come back ({Answer})", dispute.Id, dispute.ServiceRequestId, answer);

        await CompleteAsync(
            [new ServicePaymentNotice(ServicePaymentNoticeKind.DisputeRedoAnswered, dispute.ServiceRequestPaymentId, DisputeId: dispute.Id)],
            CancellationToken.None);
        return await PayerViewAsync(dispute, cancellationToken);
    }

    public async Task<ServiceDisputeWorkProof?> FindWorkProofAsync(Guid serviceRequestId, CancellationToken cancellationToken = default)
    {
        var request = await db.ServiceRequests
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.Id == serviceRequestId)
            .Select(r => new { r.Category, r.ChecklistJson, r.WorkPhotosJson, r.CompletionNotes, r.StartedAt, r.CompletedAt })
            .FirstOrDefaultAsync(cancellationToken);
        return request is null
            ? null
            : WorkProofOf(request.Category, request.ChecklistJson, request.WorkPhotosJson, request.CompletionNotes, request.StartedAt, request.CompletedAt);
    }

    private static ServiceDisputeWorkProof WorkProofOf(
        string? category,
        string? checklistJson,
        string? workPhotosJson,
        string? completionNotes,
        DateTime? startedAt,
        DateTime? completedAt) =>
        new(
            WorkProofProfile.For(category)?.Kind,
            ServiceRequestJson.ReadChecklist(checklistJson),
            ServiceRequestJson.ReadPhotos(workPhotosJson),
            completionNotes,
            startedAt,
            completedAt);

    public async Task<IReadOnlyDictionary<Guid, ServiceDisputeBadge>> FindBadgesForHostAsync(
        IReadOnlyCollection<Guid> serviceRequestIds,
        Guid hostOrgId,
        CancellationToken cancellationToken = default)
    {
        if (serviceRequestIds.Count == 0)
            return new Dictionary<Guid, ServiceDisputeBadge>();

        var requestIds = serviceRequestIds.Distinct().ToList();
        var rows = await db.ServicePaymentDisputes.AsNoTracking().Where(d => d.ServiceRequestPayment.PayerOrgId == hostOrgId
                        && d.ServiceRequestPayment.PayerKind == ServicePayerKind.Host
                        && requestIds.Contains(d.ServiceRequestId))
            .Select(d => new { d.ServiceRequestId, d.OpenedAt, Badge = new ServiceDisputeBadge(d.Status, d.SupplierReplyDueAt, d.RedoAnswer, d.AiAppliesAt) })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(r => r.ServiceRequestId).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.OpenedAt).First().Badge);
    }

    public async Task<IReadOnlyDictionary<Guid, ServiceDisputeBadge>> FindBadgesForSupplierAsync(
        IReadOnlyCollection<Guid> serviceRequestIds,
        Guid supplierOrgId,
        CancellationToken cancellationToken = default)
    {
        if (serviceRequestIds.Count == 0)
            return new Dictionary<Guid, ServiceDisputeBadge>();

        var requestIds = serviceRequestIds.Distinct().ToList();
        var rows = await db.ServicePaymentDisputes.AsNoTracking().Where(d => d.SupplierOrgId == supplierOrgId
                        && requestIds.Contains(d.ServiceRequestId))
            .Select(d => new { d.ServiceRequestId, d.OpenedAt, Badge = new ServiceDisputeBadge(d.Status, d.SupplierReplyDueAt, d.RedoAnswer, d.AiAppliesAt) })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(r => r.ServiceRequestId).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.OpenedAt).First().Badge);
    }

    private bool EvidenceOn => features.IsEnabled(FeatureFlags.ServiceDisputeEvidence);

    private bool AiTriageOn => features.IsEnabled(FeatureFlags.ServiceDisputeAiTriage);

    private bool CanAddPhotos(ServicePaymentDispute d, ServiceDisputeParty side) =>
        EvidenceOn && ServiceDisputeRules.IsOpen(d.Status) && ServiceDisputeEvidence.HasRoom(ServiceDisputeEvidence.Read(d.EvidenceJson), side);

    // The parties see the AI only when it decided, or will decide, alone: a proposal below the threshold is a note for the staff.
    private static ServiceDisputeAiView? PartyAiView(ServicePaymentDispute d) =>
        d.AiAppliesAt is not null || d.DecidedByAi || d.HumanReviewRequestedAt is not null ? AiViewOf(d) : null;

    internal static ServiceDisputeAiView? AiViewOf(ServicePaymentDispute d) =>
        d.AiAssessedAt is null && d.HumanReviewRequestedAt is null
            ? null
            : new ServiceDisputeAiView(
                d.AiOutcome,
                d.AiRefundCents,
                d.AiConfidence,
                ServiceDisputeAiReasons.Read(d.AiReasons).Italian,
                ReadStrings(d.AiReadJson),
                d.AiHold,
                d.AiAssessedAt,
                d.AiAppliesAt,
                d.DecidedByAi,
                d.HumanReviewRequestedAt,
                d.HumanReviewRequestedBy,
                d.HumanReviewRequestedAt is null ? null : d.DecisionDueAt,
                ServiceDisputeAiReasons.Read(d.AiReasons).English);

    private static IReadOnlyList<string> ReadStrings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private async Task<string> CurrencyOfDisputeAsync(ServicePaymentDispute d, CancellationToken cancellationToken) =>
        (await db.ServiceRequestPayments.AsNoTracking().Where(p => p.Id == d.ServiceRequestPaymentId).Select(p => p.Currency).FirstOrDefaultAsync(cancellationToken)
         ?? "eur").ToUpperInvariant();

    private async Task<ServiceDisputePayerView> PayerViewAsync(ServicePaymentDispute d, CancellationToken cancellationToken) =>
        ToPayerView(d, await CurrencyOfDisputeAsync(d, cancellationToken));

    private async Task<ServiceDisputeSupplierView> SupplierViewAsync(ServicePaymentDispute d, CancellationToken cancellationToken) =>
        ToSupplierView(d, await CurrencyOfDisputeAsync(d, cancellationToken));

    private ServiceDisputePayerView ToPayerView(ServicePaymentDispute d, string currency) => new(
        d.Id,
        d.Status,
        d.Reason,
        d.OpenedBy,
        d.NoShow,
        d.CustomerText,
        d.OpenedAt,
        d.SupplierReplyDueAt,
        SupplierReplied: d.SupplierRepliedAt is not null,
        d.ResolvedAt,
        RefundCents: d.Status == ServiceDisputeStatus.ResolvedForCustomer ? d.DecidedRefundCents : null,
        Settled: d.Status == ServiceDisputeStatus.ResolvedForCustomer && d.SettledAt is not null,
        d.CustomerAsk,
        d.SupplierOffer,
        d.SupplierReply,
        ServiceDisputeEvidence.Read(d.EvidenceJson),
        CanAddPhotos(d, ServiceDisputeParty.Payer),
        PartyAiView(d),
        ServiceDisputeAiRules.CanRequestHumanReview(d.Status, d.AiAppliesAt, d.HumanReviewRequestedAt),
        d.RedoAnswer,
        d.RedoAnsweredAt,
        ServiceDisputeRules.CanAnswerRedo(d.Status, d.SupplierOffer, d.RedoAnswer),
        currency);

    private ServiceDisputeSupplierView ToSupplierView(ServicePaymentDispute d, string currency) => new(
        d.Id,
        d.ServiceRequestId,
        d.Status,
        d.Reason,
        d.OpenedBy,
        d.NoShow,
        d.CustomerText,
        d.OpenedAt,
        d.SupplierReplyDueAt,
        d.SupplierReply,
        d.SupplierRepliedAt,
        CanReply: ServiceDisputeRules.CanReply(d.Status, alreadyReplied: d.SupplierRepliedAt is not null),
        d.ResolvedAt,
        RefundCents: d.Status == ServiceDisputeStatus.ResolvedForCustomer ? d.DecidedRefundCents : null,
        d.CustomerAsk,
        d.SupplierOffer,
        ServiceDisputeEvidence.Read(d.EvidenceJson),
        CanAddPhotos(d, ServiceDisputeParty.Supplier),
        PartyAiView(d),
        ServiceDisputeAiRules.CanRequestHumanReview(d.Status, d.AiAppliesAt, d.HumanReviewRequestedAt),
        d.RedoAnswer,
        d.RedoAnsweredAt,
        currency);
}

internal static class DisputeAlertCodes
{
    public const string Replied = "awaiting_decision:replied";

    public const string NoReply = "awaiting_decision:no_reply";

    public const string Overdue = "decision_overdue";

    public const string RefundIncomplete = "refund_incomplete";

    public const string HumanReview = "human_review";
}
