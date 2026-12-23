using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public sealed partial class SupplierPaymentService
{
    private static async Task<Stripe.Invoice?> CorrectionInvoiceAsync(ServiceRequestPayment payment, ServiceBilling? billing, CancellationToken ct)
    {
        if (!payment.Guaranteed || payment.RefundedCents != payment.AmountCents
            || billing?.GuaranteeCorrection is not { Invoice: { Length: > 0 } id, Customer: not null, Number: not null } correction
            || string.IsNullOrWhiteSpace(Stripe.StripeConfiguration.ApiKey))
            return null;

        var invoice = await new Stripe.InvoiceService().GetAsync(id,
            new Stripe.InvoiceGetOptions { Expand = ["payments.data.payment.payment_intent"] }, cancellationToken: ct);
        return invoice.CustomerId == correction.Customer && invoice.Number == correction.Number
            && invoice.Metadata?.GetValueOrDefault("servicePaymentId") == payment.Id.ToString()
            && invoice.Metadata?.GetValueOrDefault("kind") == "service_guarantee_recovery"
            && invoice.Total == payment.ApplicationFeeCents && string.Equals(invoice.Currency, payment.Currency, StringComparison.OrdinalIgnoreCase)
            ? invoice : null;
    }

    private async Task<HostGuaranteeCorrection?> GuaranteeCorrectionAsync(ServiceRequestPayment payment, ServiceBilling? billing, CancellationToken ct)
    {
        if (billing?.GuaranteeCorrection is not { Invoice: { Length: > 0 } id } correction) return null;
        Stripe.Invoice? invoice = null;
        try
        {
            invoice = await CorrectionInvoiceAsync(payment, billing, ct);
        }
        catch (Exception ex) when (ex is Stripe.StripeException or HttpRequestException)
        {
            logger.LogWarning("Guarantee invoice unavailable for service request {RequestId}", payment.ServiceRequestId);
        }
        var intent = invoice?.Payments?.Data.FirstOrDefault(row =>
            row.Status == "paid" && row.AmountPaid == payment.ApplicationFeeCents)?.Payment?.PaymentIntent;
        var status = invoice?.Status ?? "unknown";
        if (status == "paid" && intent?.Status != "succeeded") status = "unknown";
        return new HostGuaranteeCorrection(new HostServiceDocument(id, correction.Number, correction.IssuedAt),
            payment.ApplicationFeeCents, status, invoice?.StatusTransitions?.PaidAt, intent?.Id, intent?.LatestChargeId);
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
            if (reference == billing.GuaranteeCorrection?.Invoice)
                return StripeUrl((await CorrectionInvoiceAsync(payment, billing, cancellationToken))?.InvoicePdf);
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
}
