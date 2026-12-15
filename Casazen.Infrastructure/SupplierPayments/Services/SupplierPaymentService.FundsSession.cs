using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public sealed partial class SupplierPaymentService
{
    // Platform-held funds use the platform account, a transfer group and no application fee.
    private async Task<SessionIntent?> HeldSessionIntentAsync(
        ServiceRequestPayment payment, DateTime now, CancellationToken cancellationToken)
    {
        if (payment.StripePaymentIntentId is { } existingId)
        {
            var current = await ReadPlatformIntentAsync(existingId, cancellationToken);
            if (current is not null && ServiceCharges.IsPayable(current.Status))
            {
                if (HeldIntentMatches(current, payment))
                    return new SessionIntent(current.ClientSecret, null);

                current = await Platform.CancelAsync(
                    existingId, ServiceCharges.CancellationIdempotencyKey(payment.Id, existingId), cancellationToken);
            }

            if (current is not null && current.Status != "canceled")
                return null;

            payment.StripePaymentIntentId = null;
        }

        var intent = await CreateHeldIntentAsync(payment, now, cancellationToken);
        return new SessionIntent(intent.ClientSecret, null);
    }

    private async Task<PlatformCharge> CreateHeldIntentAsync(ServiceRequestPayment payment, DateTime now, CancellationToken cancellationToken)
    {
        payment.PaymentIntentCount++;
        var group = payment.TransferGroup ?? ServiceCharges.TransferGroup(payment.ServiceRequestId);
        var intent = await Platform.CreateAsync(
            new PlatformChargeRequest(
                payment.AmountCents,
                payment.Currency,
                ManualCapture: false,
                group,
                SessionMetadata(payment),
                ServiceCharges.CreationIdempotencyKey(payment.Id, payment.PaymentIntentCount),
                $"Service request {payment.ServiceRequestId}"),
            cancellationToken);
        payment.StripePaymentIntentId = intent.Id;
        payment.TransferGroup = group;
        payment.ConnectedAccountId = null;
        payment.UpdatedAt = now;
        logger.LogInformation(
            "Held payment {PaymentId} of request {RequestId}: payment intent {PaymentIntentId} created on the platform",
            payment.Id, payment.ServiceRequestId, intent.Id);
        return intent;
    }

    private static bool HeldIntentMatches(PlatformCharge current, ServiceRequestPayment payment) =>
        current.AmountCents == payment.AmountCents
        && string.Equals(current.Currency, payment.Currency, StringComparison.OrdinalIgnoreCase)
        && (current.ApplicationFeeCents ?? 0L) == 0L;
}
