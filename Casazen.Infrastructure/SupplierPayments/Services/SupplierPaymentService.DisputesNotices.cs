using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.SupplierPayments.Enums;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Email.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The e-mails of the complaint about a job paid through CasaZen (SP-15c-c), sent <b>after</b> the transaction that changed the dispute committed, through
/// the same <c>CompleteAsync</c> as every other notice of the payments: a failure is logged and never turned into an error, the change is already saved.
/// </summary>
/// <remarks>
/// The supplier's and the payer's e-mails never carry the words of either party (they are read in the app, where they are protected), nor the admin's note.
/// They are not subject to the notification switches of the supplier's console: a complaint that stops the money is not news about a request, it is
/// money waiting. The admins get ids, an amount and a code. Logs carry ids only.
/// </remarks>
public sealed partial class SupplierPaymentService
{
    private async Task SendDisputeNoticeAsync(ServiceRequestPayment payment, ServicePaymentNotice notice, CancellationToken cancellationToken)
    {
        if (notice.DisputeId is not { } disputeId)
            return;

        var dispute = await db.ServicePaymentDisputes
            .AsNoTracking()
            .Where(d => d.Id == disputeId)
            .FirstOrDefaultAsync(cancellationToken);
        if (dispute is null)
            return;

        var context = await ReadContextAsync(payment, cancellationToken);
        switch (notice.Kind)
        {
            case ServicePaymentNoticeKind.DisputeOpened:
                await SendAdminUpdateAsync(dispute, context, payment.Currency, opened: true, cancellationToken);
                await SendDisputeOpenedAsync(payment, dispute, context, cancellationToken);
                break;
            case ServicePaymentNoticeKind.DisputeReplied:
                await SendDisputeRepliedAsync(payment, dispute, context, cancellationToken);
                break;
            case ServicePaymentNoticeKind.DisputeRedoAnswered:
                await SendDisputeRedoAnsweredAsync(payment, dispute, context, cancellationToken);
                break;
            case ServicePaymentNoticeKind.DisputeResolved:
                await SendAdminUpdateAsync(dispute, context, payment.Currency, opened: false, cancellationToken);
                await SendDisputeResolvedAsync(payment, dispute, context, cancellationToken);
                break;
            case ServicePaymentNoticeKind.DisputeWithdrawn:
                await SendDisputeWithdrawnAsync(payment, context, cancellationToken);
                break;
            case ServicePaymentNoticeKind.DisputeAdminAlert:
                await SendDisputeAdminAlertAsync(payment, dispute, context, notice.Detail, cancellationToken);
                break;
            case ServicePaymentNoticeKind.DisputeAiDecision:
                await SendDisputeAiDecisionAsync(payment, dispute, context, cancellationToken);
                break;
        }
    }

    private async Task SendDisputeOpenedAsync(
        ServiceRequestPayment payment,
        ServicePaymentDispute dispute,
        PaymentContext context,
        CancellationToken cancellationToken)
    {
        var supplier = await ReadSupplierEmailAsync(payment.SupplierOrgId, cancellationToken);
        if (string.IsNullOrWhiteSpace(supplier))
        {
            logger.LogWarning("Dispute {DisputeId}: supplier {SupplierOrgId} has no email, the notice was not queued", dispute.Id, payment.SupplierOrgId);
        }
        else
        {
            var content = EmailTemplates.ServiceDisputeOpenedToSupplier(
                await ReadOrgCultureAsync(payment.SupplierOrgId, cancellationToken),
                context.ServiceName,
                dispute.Reason,
                dispute.NoShow,
                PayableToSupplier(payment),
                dispute.SupplierReplyDueAt,
                links.SupplierRequest(payment.ServiceRequestId) + "?section=dispute", currency: payment.Currency);
            if (!emailQueue.Enqueue(supplier, content, EmailTemplates.Names.ServiceDisputeOpenedSupplier))
                logger.LogWarning("The notice of dispute {DisputeId} to the supplier was not queued", dispute.Id);
        }

        await PushToSupplierAsync(payment, PushDeliveryKeys.ServiceDisputeOpened(dispute.Id), PushTypes.ServiceDisputeOpened,
            culture => EmailTemplates.ServiceDisputeOpenedPush(culture, context.ServiceName), cancellationToken);
        await PushToHostAsync(payment, context, PushDeliveryKeys.HostDisputeOpened(dispute.Id), PushTypes.HostDisputeOpened,
            culture => EmailTemplates.HostDisputeOpenedPush(culture, context.ServiceName), cancellationToken);

        var payer = await ReadPayerContactAsync(payment, cancellationToken);
        if (payer is not { } contact)
            return;

        var content2 = EmailTemplates.ServiceDisputeOpenedToPayer(
            contact.Culture,
            context.SupplierName,
            context.ServiceName,
            byCasaZen: dispute.OpenedBy == ServiceDisputeOpener.System,
            dispute.SupplierReplyDueAt,
            PayerPageUrl(payment, context, await ReadBookingManageUrlAsync(payment, cancellationToken)));
        if (!emailQueue.Enqueue(contact.Email, content2, EmailTemplates.Names.ServiceDisputeOpenedPayer))
            logger.LogWarning("The notice of dispute {DisputeId} to the payer was not queued", dispute.Id);
    }

    private async Task SendDisputeRepliedAsync(
        ServiceRequestPayment payment,
        ServicePaymentDispute dispute,
        PaymentContext context,
        CancellationToken cancellationToken)
    {
        await PushToHostAsync(
            payment,
            context,
            PushDeliveryKeys.ServiceDisputeReplied(dispute.Id),
            PushTypes.ServiceDisputeReplied,
            culture => EmailTemplates.ServiceDisputeRepliedPush(culture, context.ServiceName),
            cancellationToken);

        var payer = await ReadPayerContactAsync(payment, cancellationToken);
        if (payer is not { } contact)
            return;

        emailQueue.Enqueue(
            contact.Email,
            EmailTemplates.ServiceDisputeRepliedToPayer(
                contact.Culture, context.SupplierName, context.ServiceName, PayerPageUrl(payment, context, await ReadBookingManageUrlAsync(payment, cancellationToken))),
            EmailTemplates.Names.ServiceDisputeRepliedPayer);
    }

    private async Task SendDisputeResolvedAsync(
        ServiceRequestPayment payment,
        ServicePaymentDispute dispute,
        PaymentContext context,
        CancellationToken cancellationToken)
    {
        var forCustomer = dispute.Status == ServiceDisputeStatus.ResolvedForCustomer;
        var refund = forCustomer ? dispute.DecidedRefundCents ?? 0 : 0;

        await PushToHostAsync(
            payment,
            context,
            PushDeliveryKeys.ServiceDisputeResolved(dispute.Id, toHost: true),
            PushTypes.ServiceDisputeResolved,
            culture => EmailTemplates.ServiceDisputeResolvedPush(culture, context.ServiceName, toHost: true),
            cancellationToken);
        await PushToSupplierAsync(
            payment,
            PushDeliveryKeys.ServiceDisputeResolved(dispute.Id, toHost: false),
            PushTypes.ServiceDisputeResolved,
            culture => EmailTemplates.ServiceDisputeResolvedPush(culture, context.ServiceName, toHost: false),
            cancellationToken);

        var payer = await ReadPayerContactAsync(payment, cancellationToken);
        if (payer is { } contact)
        {
            emailQueue.Enqueue(
                contact.Email,
                EmailTemplates.ServiceDisputeResolvedToPayer(contact.Culture, context.SupplierName, context.ServiceName, forCustomer, refund, payment.Currency,
                    PayerPageUrl(payment, context, await ReadBookingManageUrlAsync(payment, cancellationToken)), dispute.NoShow),
                EmailTemplates.Names.ServiceDisputeResolvedPayer);
        }

        var supplier = await ReadSupplierEmailAsync(payment.SupplierOrgId, cancellationToken);
        if (string.IsNullOrWhiteSpace(supplier))
            return;

        var remaining = forCustomer ? Math.Max(0, payment.NetCents - SupplierRefundShare(payment, dispute.RefundTargetCents ?? refund)) : PayableToSupplier(payment);
        emailQueue.Enqueue(
            supplier,
            EmailTemplates.ServiceDisputeResolvedToSupplier(
                await ReadOrgCultureAsync(payment.SupplierOrgId, cancellationToken),
                context.ServiceName,
                forCustomer,
                PayableToSupplier(payment),
                payment.Guaranteed ? ServiceGuarantee.SupplierRefundShare(payment.NetCents, refund) : refund,
                remaining,
                links.SupplierRequest(payment.ServiceRequestId) + "?section=dispute", currency: payment.Currency, noShow: dispute.NoShow),
            EmailTemplates.Names.ServiceDisputeResolvedSupplier);
    }

    private async Task SendDisputeWithdrawnAsync(ServiceRequestPayment payment, PaymentContext context, CancellationToken cancellationToken)
    {
        var supplier = await ReadSupplierEmailAsync(payment.SupplierOrgId, cancellationToken);
        if (string.IsNullOrWhiteSpace(supplier))
            return;

        emailQueue.Enqueue(
            supplier,
            EmailTemplates.ServiceDisputeWithdrawnToSupplier(
                await ReadOrgCultureAsync(payment.SupplierOrgId, cancellationToken), context.ServiceName, PayableToSupplier(payment), currency: payment.Currency),
            EmailTemplates.Names.ServiceDisputeWithdrawnSupplier);
    }

    private Task<List<string>> DisputeAdminsAsync(CancellationToken cancellationToken) =>
        PlatformAdministrators.Of(db)
            .AsNoTracking()
            .Where(u => u.IsActive && u.Email != string.Empty)
            .Select(u => u.Email)
            .Distinct()
            .ToListAsync(cancellationToken);

    private async Task SendAdminUpdateAsync(ServicePaymentDispute dispute, PaymentContext context, string currency, bool opened, CancellationToken cancellationToken)
    {
        NotifyDisputeStaff(dispute.Id, opened ? "staff-dispute-opened" : "staff-dispute-resolved");
        var content = EmailTemplates.ServiceDisputeAdminUpdate(
            EmailTemplates.DefaultCulture, context.ServiceName, links.AdminServiceDispute(dispute.Id), opened,
            dispute.Status == ServiceDisputeStatus.ResolvedForCustomer, dispute.DecidedRefundCents ?? 0, currency);
        foreach (var admin in await DisputeAdminsAsync(cancellationToken))
        {
            if (!emailQueue.Enqueue(admin, content, EmailTemplates.Names.ServiceDisputeAdminUpdate))
                logger.LogWarning("Admin update for dispute {DisputeId} was not queued", dispute.Id);
        }
    }

    private void NotifyDisputeStaff(Guid disputeId, string type, string? eventCode = null)
    {
        try
        {
            pushNotifications.Enqueue(
                $"dispute:{disputeId:N}:{type}:{eventCode}", PushAudience.PlatformStaff(disputeId),
                new PushNotificationPayload(string.Empty, string.Empty, type, BookingId: null, Route: string.Empty));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not notify staff about dispute {DisputeId}", disputeId);
        }
    }

    private async Task SendDisputeAdminAlertAsync(
        ServiceRequestPayment payment,
        ServicePaymentDispute dispute,
        PaymentContext context,
        string? detail,
        CancellationToken cancellationToken)
    {
        NotifyDisputeStaff(dispute.Id, "staff-dispute-action", detail);
        var admins = await DisputeAdminsAsync(cancellationToken);
        if (admins.Count == 0)
        {
            logger.LogError("No active platform admin has an email: the alert of dispute {DisputeId} could not be sent", dispute.Id);
            return;
        }

        if (detail == DisputeAlertCodes.HumanReview && dispute.HumanReviewRequestedBy == ServiceDisputeParty.Payer)
            await SendHumanReviewToSupplierAsync(payment, dispute, context, cancellationToken);

        var content = EmailTemplates.ServiceDisputeAdminAlert(
            EmailTemplates.DefaultCulture, dispute.Id, payment.Id, payment.ServiceRequestId, context.SupplierName, payment.AmountCents, detail, links.AdminServiceDispute(dispute.Id), currency: payment.Currency);
        foreach (var admin in admins)
        {
            if (!emailQueue.Enqueue(admin, content, EmailTemplates.Names.ServiceDisputeAdminAlert))
                logger.LogWarning("The alert of dispute {DisputeId} was not queued for one admin", dispute.Id);
        }
    }

    private async Task SendDisputeAiDecisionAsync(
        ServiceRequestPayment payment,
        ServicePaymentDispute dispute,
        PaymentContext context,
        CancellationToken cancellationToken)
    {
        if (dispute is not { AiAppliesAt: { } appliesAt, AiOutcome: { } outcome })
            return;

        var forCustomer = outcome == ServiceDisputeStatus.ResolvedForCustomer;
        var refund = forCustomer ? dispute.AiRefundCents ?? 0 : 0;

        var payer = await ReadPayerContactAsync(payment, cancellationToken);
        if (payer is { } contact)
        {
            emailQueue.Enqueue(
                contact.Email,
                EmailTemplates.ServiceDisputeAiDecisionToPayer(
                    contact.Culture,
                    context.SupplierName,
                    context.ServiceName,
                    forCustomer,
                    refund,
                    appliesAt,
                    PayerPageUrl(payment, context, await ReadBookingManageUrlAsync(payment, cancellationToken)),
                    currency: payment.Currency),
                EmailTemplates.Names.ServiceDisputeAiDecisionPayer);
        }

        var supplier = await ReadSupplierEmailAsync(payment.SupplierOrgId, cancellationToken);
        if (!string.IsNullOrWhiteSpace(supplier))
        {
            emailQueue.Enqueue(
                supplier,
                EmailTemplates.ServiceDisputeAiDecisionToSupplier(
                    await ReadOrgCultureAsync(payment.SupplierOrgId, cancellationToken),
                    context.ServiceName,
                    forCustomer,
                    refund,
                    appliesAt,
                    links.SupplierRequest(payment.ServiceRequestId),
                    currency: payment.Currency),
                EmailTemplates.Names.ServiceDisputeAiDecisionSupplier);
        }

        await PushToSupplierAsync(
            payment,
            PushDeliveryKeys.ServiceDisputeAiDecision(dispute.Id),
            PushTypes.ServiceDisputeAiDecision,
            culture => EmailTemplates.ServiceDisputeAiDecisionPush(culture, context.ServiceName),
            cancellationToken);
        await PushToHostAsync(
            payment,
            context,
            PushDeliveryKeys.ServiceDisputeAiDecisionToHost(dispute.Id),
            PushTypes.ServiceDisputeAiDecision,
            culture => EmailTemplates.ServiceDisputeAiDecisionHostPush(culture, context.ServiceName),
            cancellationToken);
    }

    private async Task SendHumanReviewToSupplierAsync(
        ServiceRequestPayment payment,
        ServicePaymentDispute dispute,
        PaymentContext context,
        CancellationToken cancellationToken)
    {
        var supplier = await ReadSupplierEmailAsync(payment.SupplierOrgId, cancellationToken);
        if (!string.IsNullOrWhiteSpace(supplier))
        {
            emailQueue.Enqueue(
                supplier,
                EmailTemplates.ServiceDisputeHumanReviewToSupplier(
                    await ReadOrgCultureAsync(payment.SupplierOrgId, cancellationToken), context.ServiceName, links.SupplierRequest(payment.ServiceRequestId)),
                EmailTemplates.Names.ServiceDisputeHumanReviewSupplier);
        }

        await PushToSupplierAsync(
            payment,
            PushDeliveryKeys.ServiceDisputeHumanReview(dispute.Id),
            PushTypes.ServiceDisputeHumanReview,
            culture => EmailTemplates.ServiceDisputeHumanReviewPush(culture, context.ServiceName),
            cancellationToken);
    }

    private async Task SendDisputeRedoAnsweredAsync(
        ServiceRequestPayment payment,
        ServicePaymentDispute dispute,
        PaymentContext context,
        CancellationToken cancellationToken)
    {
        if (dispute.RedoAnswer == ServiceDisputeRedoAnswer.None)
            return;

        var accepted = dispute.RedoAnswer == ServiceDisputeRedoAnswer.Accepted;
        var supplier = await ReadSupplierEmailAsync(payment.SupplierOrgId, cancellationToken);
        if (!string.IsNullOrWhiteSpace(supplier))
        {
            emailQueue.Enqueue(
                supplier,
                EmailTemplates.ServiceDisputeRedoAnsweredToSupplier(
                    await ReadOrgCultureAsync(payment.SupplierOrgId, cancellationToken), context.ServiceName, accepted, links.SupplierRequest(payment.ServiceRequestId)),
                EmailTemplates.Names.ServiceDisputeRedoAnsweredSupplier);
        }

        await PushToSupplierAsync(
            payment,
            PushDeliveryKeys.ServiceDisputeRedoAnswered(dispute.Id),
            PushTypes.ServiceDisputeRedoAnswered,
            culture => EmailTemplates.ServiceDisputeRedoAnsweredPush(culture, context.ServiceName, accepted),
            cancellationToken);
    }

    private async Task PushToSupplierAsync(
        ServiceRequestPayment payment,
        string deliveryKey,
        string type,
        Func<System.Globalization.CultureInfo, PushText> text,
        CancellationToken cancellationToken)
    {
        var push = text(await ReadOrgCultureAsync(payment.SupplierOrgId, cancellationToken));
        pushNotifications.Enqueue(
            deliveryKey,
            PushAudience.SupplierOrg(payment.SupplierOrgId),
            new PushNotificationPayload(push.Title, push.Body, type, BookingId: null, PushRoutes.SupplierRequest(payment.ServiceRequestId), payment.ServiceRequestId));
    }

    // Only a host payer has an app to be told in: the customer of a showcase is reached by e-mail.
    private async Task PushToHostAsync(
        ServiceRequestPayment payment,
        PaymentContext context,
        string deliveryKey,
        string type,
        Func<System.Globalization.CultureInfo, PushText> text,
        CancellationToken cancellationToken)
    {
        if (payment is not { PayerKind: ServicePayerKind.Host, PayerOrgId: { } hostOrgId })
            return;

        var push = text(await ReadOrgCultureAsync(hostOrgId, cancellationToken));
        pushNotifications.Enqueue(
            deliveryKey,
            context.PropertyId is { } propertyId ? PushAudience.PropertyHosts(propertyId) : PushAudience.OrgHosts(hostOrgId),
            new PushNotificationPayload(push.Title, push.Body, type, BookingId: null, PushRoutes.HostServiceRequest(payment.ServiceRequestId), payment.ServiceRequestId));
    }

    private string? PayerPageUrl(ServiceRequestPayment payment, PaymentContext context, string? showcaseUrl) =>
        payment is { PayerKind: ServicePayerKind.Host, PayerOrgId: not null }
            ? links.HostServiceRequest(payment.ServiceRequestId, context.RentalContext == ServiceRequestRentalContext.LongRent)
            : showcaseUrl;

    private static int PayableToSupplier(ServiceRequestPayment payment) =>
        HeldPaymentRules.ReleasableCents(payment.NetCents, SupplierRefundShare(payment, payment.RefundedCents), 0);

    private async Task<string?> ReadBookingManageUrlAsync(ServiceRequestPayment payment, CancellationToken cancellationToken)
    {
        if (payment.PayerOrgId is not null)
            return null;

        var code = await db.ServiceRequests
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.Id == payment.ServiceRequestId)
            .Select(r => r.PublicCode)
            .FirstOrDefaultAsync(cancellationToken);

        var slug = await db.SupplierProfiles
            .AsNoTracking()
            .Where(sp => sp.OrgId == payment.SupplierOrgId)
            .Select(sp => sp.ShowcaseSlug)
            .FirstOrDefaultAsync(cancellationToken);

        return string.IsNullOrWhiteSpace(slug) ? null : links.SupplierBookingRequest(slug, code);
    }
}
