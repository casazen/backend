using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Email.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The emails that follow a webhook, a sync or a refund (SP-15b), sent <b>after</b> the transaction that changed the payment
/// committed: the receipt to the supplier, the new link of a payment that failed after it was accepted, the alert to the admins, the
/// refund to the payer and the supplier. A failure here is logged and never turned into an error: the change is already saved.
/// </summary>
public sealed partial class SupplierPaymentService
{
    public async Task CompleteAsync(IReadOnlyList<ServicePaymentNotice> notices, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notices);
        foreach (var notice in notices)
        {
            try
            {
                await CompleteOneAsync(notice, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The {Kind} notice of service payment {PaymentId} could not be sent", notice.Kind, notice.PaymentId);
            }
        }
    }

    private async Task CompleteOneAsync(ServicePaymentNotice notice, CancellationToken cancellationToken)
    {
        var payment = await db.ServiceRequestPayments.AsNoTracking().Where(p => p.Id == notice.PaymentId).FirstOrDefaultAsync(cancellationToken);
        if (payment is null)
            return;

        switch (notice.Kind)
        {
            case ServicePaymentNoticeKind.Received:
                await SendReceiptAsync(payment, cancellationToken);
                break;

            case ServicePaymentNoticeKind.FailedInFlight:
                await IssueAndSendLinkAsync(payment.Id, payment.ServiceRequestId, LinkKind.Retry, cancellationToken);
                break;

            case ServicePaymentNoticeKind.NeedsReview:
            case ServicePaymentNoticeKind.Disputed:
                await SendAdminAlertAsync(payment, dispute: notice.Kind == ServicePaymentNoticeKind.Disputed, notice.Detail, cancellationToken);
                break;

            case ServicePaymentNoticeKind.Refunded when notice.RefundId is { } refundId:
                await SendRefundNoticesAsync(payment, refundId, cancellationToken);
                break;

            case ServicePaymentNoticeKind.Released:
                await SendReceiptAsync(payment, cancellationToken);
                break;

            case ServicePaymentNoticeKind.SupplierAccountNotReady:
                await SendAccountNotReadyAsync(payment, cancellationToken);
                break;

            case ServicePaymentNoticeKind.FundsAlert:
                await SendFundsAlertAsync(payment, notice.Detail, cancellationToken);
                break;

            case ServicePaymentNoticeKind.DisputeOpened
                or ServicePaymentNoticeKind.DisputeReplied
                or ServicePaymentNoticeKind.DisputeResolved
                or ServicePaymentNoticeKind.DisputeWithdrawn
                or ServicePaymentNoticeKind.DisputeAdminAlert
                or ServicePaymentNoticeKind.DisputeAiDecision
                or ServicePaymentNoticeKind.DisputeRedoAnswered:
                await SendDisputeNoticeAsync(payment, notice, cancellationToken);
                break;
        }
    }

    /// <summary>
    /// The supplier is owed money that CasaZen cannot transfer because its Stripe account cannot receive it yet (SP-15c-a): it is asked to
    /// complete the account. Sent once per payment (when the release first waits for it), ignoring the notification switches of the console: it
    /// is not news about a request, it is money waiting for the supplier.
    /// </summary>
    private async Task SendAccountNotReadyAsync(ServiceRequestPayment payment, CancellationToken cancellationToken)
    {
        var recipient = await ReadSupplierEmailAsync(payment.SupplierOrgId, cancellationToken);
        if (string.IsNullOrWhiteSpace(recipient))
        {
            logger.LogWarning("Held payment {PaymentId}: supplier {SupplierOrgId} has no email, the account notice was not queued", payment.Id, payment.SupplierOrgId);
            return;
        }

        var context = await ReadContextAsync(payment, cancellationToken);
        var content = EmailTemplates.ServiceFundsAccountNotReady(
            EmailTemplates.DefaultCulture, context.ServiceName, payment.NetCents, links.SupplierSettings(), currency: payment.Currency);
        if (!emailQueue.Enqueue(recipient, content, EmailTemplates.Names.ServiceFundsAccountNotReady))
            logger.LogWarning("The account notice of held payment {PaymentId} was not queued", payment.Id);
    }

    private async Task SendFundsAlertAsync(ServiceRequestPayment payment, string? detail, CancellationToken cancellationToken)
    {
        var admins = await db.Users
            .AsNoTracking()
            .Where(u => u.IsActive && u.Role == UserRole.Admin && u.Email != string.Empty)
            .Select(u => u.Email)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (admins.Count == 0)
        {
            logger.LogError("No active platform admin has an email: the funds alert of payment {PaymentId} could not be sent", payment.Id);
            return;
        }

        var context = await ReadContextAsync(payment, cancellationToken);
        var content = EmailTemplates.ServiceFundsAlert(
            EmailTemplates.DefaultCulture, payment.Id, payment.ServiceRequestId, context.SupplierName, payment.AmountCents, detail, currency: payment.Currency);
        foreach (var admin in admins)
        {
            if (!emailQueue.Enqueue(admin, content, EmailTemplates.Names.ServiceFundsAlert))
                logger.LogWarning("The funds alert of payment {PaymentId} was not queued for one admin", payment.Id);
        }
    }

    /// <summary>
    /// Where to write to the payer of a payment: the contact address of the host org, or, for a private customer of a showcase, the address and
    /// the language the customer gave (read through the reader of the customers, never from the table). Null when there is none, or the
    /// customer was anonymized.
    /// </summary>
    private async Task<(string Email, System.Globalization.CultureInfo Culture)?> ReadPayerContactAsync(
        ServiceRequestPayment payment,
        CancellationToken cancellationToken)
    {
        if (payment.PayerOrgId is not null)
        {
            var orgEmail = await ReadPayerEmailAsync(payment.PayerOrgId, cancellationToken);
            return string.IsNullOrWhiteSpace(orgEmail) ? null : (orgEmail, await ReadOrgCultureAsync(payment.PayerOrgId.Value, cancellationToken));
        }

        if (customerReader is null)
            return null;

        var customerId = await db.ServiceRequests
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => r.Id == payment.ServiceRequestId)
            .Select(r => r.CustomerId)
            .FirstOrDefaultAsync(cancellationToken);
        if (customerId is not { } id)
            return null;

        var contact = await customerReader.FindContactAsync(payment.SupplierOrgId, id, cancellationToken);
        return contact is { Anonymized: false } && !string.IsNullOrWhiteSpace(contact.Email)
            ? (contact.Email, EmailTemplates.CultureOf(contact.Locale))
            : null;
    }

    /// <summary>
    /// The receipt to the supplier: price gross, the commission, the net, by e-mail, and a push with the net (SP-16d). The net is before Stripe's
    /// own fees and nothing is said about the payout. It is the notice «Pagamenti ricevuti»
    /// (<see cref="SupplierNotificationKind.PaymentReceived"/>): a supplier that turned it off is sent neither. It is not sent for a payment the
    /// supplier recorded as received outside CasaZen (that path creates no <c>Received</c> notice).
    /// </summary>
    private async Task SendReceiptAsync(ServiceRequestPayment payment, CancellationToken cancellationToken)
    {
        if (!await SupplierNotificationPreferences.AllowsAsync(db, payment.SupplierOrgId, SupplierNotificationKind.PaymentReceived, cancellationToken))
            return;

        var context = await ReadContextAsync(payment, cancellationToken);
        var recipient = await ReadSupplierEmailAsync(payment.SupplierOrgId, cancellationToken);
        if (string.IsNullOrWhiteSpace(recipient))
        {
            logger.LogWarning("Service payment {PaymentId} paid: supplier {SupplierOrgId} has no email, no receipt queued", payment.Id, payment.SupplierOrgId);
        }
        else
        {
            var content = EmailTemplates.ServicePaymentReceived(
                EmailTemplates.DefaultCulture,
                context.ServiceName,
                context.PropertyName,
                payment.AmountCents,
                payment.CommissionPercent,
                payment.ApplicationFeeCents,
                payment.NetCents,
                payment.PaidAt ?? Now(),
                links.SupplierInbox(), currency: payment.Currency);
            if (!emailQueue.Enqueue(recipient, content, EmailTemplates.Names.ServicePaymentReceived))
                logger.LogWarning("The receipt of service payment {PaymentId} was not queued", payment.Id);
        }

        var push = EmailTemplates.ServicePaymentReceivedPush(EmailTemplates.DefaultCulture, context.ServiceName, payment.NetCents, currency: payment.Currency);
        pushNotifications.Enqueue(
            PushDeliveryKeys.ServicePaymentReceived(payment.Id),
            PushAudience.SupplierOrg(payment.SupplierOrgId),
            new PushNotificationPayload(push.Title, push.Body, PushTypes.ServicePaymentReceived, BookingId: null, PushRoutes.SupplierRequest(payment.ServiceRequestId), payment.ServiceRequestId));
    }

    private async Task SendAdminAlertAsync(ServiceRequestPayment payment, bool dispute, string? detail, CancellationToken cancellationToken)
    {
        var admins = await db.Users
            .AsNoTracking()
            .Where(u => u.IsActive && u.Role == UserRole.Admin && u.Email != string.Empty)
            .Select(u => u.Email)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (admins.Count == 0)
        {
            logger.LogError(
                "No active platform admin has an email: the {Kind} alert of service payment {PaymentId} could not be sent",
                dispute ? "dispute" : "review", payment.Id);
            return;
        }

        var context = await ReadContextAsync(payment, cancellationToken);
        var content = EmailTemplates.ServicePaymentAdminAlert(
            EmailTemplates.DefaultCulture, dispute, payment.Id, payment.ServiceRequestId, context.SupplierName, payment.AmountCents, detail, currency: payment.Currency);
        foreach (var admin in admins)
        {
            if (!emailQueue.Enqueue(admin, content, EmailTemplates.Names.ServicePaymentAdminAlert))
                logger.LogWarning("The alert of service payment {PaymentId} was not queued for one admin", payment.Id);
        }
    }

    private async Task SendRefundNoticesAsync(ServiceRequestPayment payment, Guid refundId, CancellationToken cancellationToken)
    {
        var refund = await db.ServiceRequestPaymentRefunds.AsNoTracking().Where(r => r.Id == refundId).FirstOrDefaultAsync(cancellationToken);
        if (refund is null || refund.Status != ServicePaymentRefundStatus.Succeeded)
            return;

        var context = await ReadContextAsync(payment, cancellationToken);

        var payer = await ReadPayerContactAsync(payment, cancellationToken);
        if (payer is { } contact)
        {
            var content = EmailTemplates.ServicePaymentRefundedToPayer(
                contact.Culture, context.SupplierName, context.ServiceName, context.PropertyName, refund.AmountCents,
                payment.Currency, PayerPageUrl(payment, context, null));
            if (!emailQueue.Enqueue(contact.Email, content, EmailTemplates.Names.ServicePaymentRefundedPayer))
                logger.LogWarning("The payer receipt for refund {RefundId} was not queued", refundId);
        }
        else
        {
            logger.LogWarning("No payer contact for refund {RefundId}", refundId);
        }

        if (refund.Origin == ServicePaymentRefundOrigin.System && refund.Reason?.StartsWith("dispute:", StringComparison.Ordinal) == true)
        {
            if (Guid.TryParse(refund.Reason["dispute:".Length..], out var disputeId))
                NotifyDisputeStaff(disputeId, "staff-dispute-refunded", refundId.ToString("N"));
            PushText Receipt(System.Globalization.CultureInfo culture) =>
                EmailTemplates.ServiceRefundIssuedPush(culture, context.ServiceName, refund.AmountCents, payment.Currency);
            await PushToHostAsync(payment, context, PushDeliveryKeys.ServiceRefundIssued(refundId, true), PushTypes.ServiceRefundIssued, Receipt, cancellationToken);
            await PushToSupplierAsync(payment, PushDeliveryKeys.ServiceRefundIssued(refundId, false), PushTypes.ServiceRefundIssued, Receipt, cancellationToken);
        }

        // A refund CasaZen made itself because the request closed is not news for the supplier, who closed or lost it: only a refund an
        // admin made or one made outside CasaZen is told to it (SP-15c-a).
        if (refund.Origin == ServicePaymentRefundOrigin.System)
            return;

        var supplier = await ReadSupplierEmailAsync(payment.SupplierOrgId, cancellationToken);
        if (!string.IsNullOrWhiteSpace(supplier))
        {
            emailQueue.Enqueue(
                supplier,
                EmailTemplates.ServicePaymentRefundedToSupplier(
                    EmailTemplates.DefaultCulture,
                    context.ServiceName,
                    context.PropertyName,
                    refund.AmountCents,
                    refund.ApplicationFeeRefundedCents ?? 0,
                    links.SupplierInbox(), currency: payment.Currency),
                EmailTemplates.Names.ServicePaymentRefundedSupplier);
        }
    }

    private async Task<System.Globalization.CultureInfo> ReadOrgCultureAsync(Guid orgId, CancellationToken cancellationToken)
    {
        var language = await db.Orgs.AsNoTracking().Where(o => o.Id == orgId).Select(o => o.DefaultLanguage).FirstOrDefaultAsync(cancellationToken);
        return EmailTemplates.CultureOf(language);
    }

    private async Task<string?> ReadSupplierEmailAsync(Guid supplierOrgId, CancellationToken cancellationToken)
    {
        var email = await db.SupplierProfiles
            .AsNoTracking()
            .Where(sp => sp.OrgId == supplierOrgId)
            .Select(sp => sp.Email)
            .FirstOrDefaultAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(email))
            return email;

        return await db.Orgs
            .AsNoTracking()
            .Where(o => o.Id == supplierOrgId)
            .Select(o => o.ContactEmail)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
