using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public sealed partial class SupplierPaymentService
{
    // Platform-held funds use the platform account, a transfer group and no application fee.
    private async Task<SessionIntent?> HeldSessionIntentAsync(
        ServiceRequestPayment payment, DateTime now, bool manualCapture, CancellationToken cancellationToken)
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

        var intent = await CreateHeldIntentAsync(payment, now, cancellationToken, manualCapture);
        return new SessionIntent(intent.ClientSecret, null);
    }

    private async Task<ServiceRequestPayment> HostAuthorizationTermsAsync(ServiceRequest request, CancellationToken cancellationToken)
    {
        var quote = ServiceRequestQuoteRules.PendingOf(request);
        var amount = quote?.TotalCents ?? ServiceRequestPricing.ReferenceAmount(request.QuotedAmountCents, request.EstimatedAmountCents);
        if (amount is not { } price || price < options.Value.MinAmountCents)
            throw new DomainRuleException(ServicePaymentErrors.AmountRequired, ServicePaymentErrors.AmountRequiredMessageKey);
        if (!await CanAuthorizeAsync(request.SupplierOrgId, price, cancellationToken))
            throw SupplierNotReady();

        IReadOnlyList<ServiceRequestPriceLine> lines = quote is null
            ? ServiceRequestJson.ReadPriceLines(request.PriceLinesJson)
            : ServiceRequestQuoteRules.AsPriceLines(quote.Lines);
        if (lines.Count == 0)
            lines = [new ServiceRequestPriceLine(ServiceRequestPriceLineKinds.Base, request.ServiceNameSnapshot ?? request.Category, price)];
        return await NewPaymentAsync(request, price, lines, Now(), cancellationToken, requireHeld: true);
    }

    private static bool MatchesHostAuthorization(ServiceRequestPayment payment, ServiceRequestPayment expected) =>
        payment is
        {
            PayerKind: ServicePayerKind.Host, FundsModel: ServiceFundsModel.PlatformHeld, PrepaidAtAcceptance: true,
            CommissionAddedToPrice: true, StripePaymentIntentId: not null, RefundedCents: 0
        }
        && payment.PayerOrgId == expected.PayerOrgId && payment.SupplierOrgId == expected.SupplierOrgId
        && payment.AmountCents == expected.AmountCents && payment.Currency == expected.Currency
        && payment.NetCents == expected.NetCents && payment.ApplicationFeeCents == expected.ApplicationFeeCents
        && ServiceRequestJson.ReadPriceLines(payment.LineItemsJson).SequenceEqual(ServiceRequestJson.ReadPriceLines(expected.LineItemsJson));

    private async Task PrepareHostAuthorizationAsync(Guid requestId, Guid hostOrgId, CancellationToken cancellationToken)
    {
        await using var transaction = await LockAsync(requestId, cancellationToken);
        var request = await db.ServiceRequests.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.Id == requestId && r.OrgId == hostOrgId && r.HostSurchargePercent > 0
                && r.RentalContext != ServiceRequestRentalContext.Showcase && r.Status == ServiceRequestStatus.Richiesto)
            .SingleOrDefaultAsync(cancellationToken);
        if (request is null)
            return;

        var expected = await HostAuthorizationTermsAsync(request, cancellationToken);
        var current = await db.ServiceRequestPayments
            .Where(p => p.ServiceRequestId == requestId && p.PayerOrgId == hostOrgId && p.Status != ServicePaymentStatus.Canceled)
            .SingleOrDefaultAsync(cancellationToken);
        if (current is not null)
        {
            await db.Entry(current).ReloadAsync(cancellationToken);
            if (MatchesHostAuthorization(current, expected)
                && !(current.Status == ServicePaymentStatus.Authorized && HeldPaymentRules.AuthorizationLapsed(current.AuthorizationExpiresAt, Now())))
                return;
            if (!current.PrepaidAtAcceptance || current.Status is not (ServicePaymentStatus.Requested or ServicePaymentStatus.Failed or ServicePaymentStatus.Authorized))
                throw InFlight();
            var outcome = current.StripePaymentIntentId is null
                ? DropWithoutIntent(current, Now())
                : await TryCancelAuthorizationAsync(current, Now(), cancellationToken);
            await SaveAsync(cancellationToken);
            if (outcome != AuthorizationOutcome.Canceled)
            {
                await CommitAsync(transaction, cancellationToken);
                throw InFlight();
            }
        }

        await CreateHeldIntentAsync(expected, Now(), cancellationToken, manualCapture: true);
        db.ServiceRequestPayments.Add(expected);
        await SaveAsync(cancellationToken);
        await CommitAsync(transaction, cancellationToken);
    }

    private async Task<PlatformCharge> CreateHeldIntentAsync(ServiceRequestPayment payment, DateTime now, CancellationToken cancellationToken, bool manualCapture = false)
    {
        payment.PaymentIntentCount++;
        var group = payment.TransferGroup ?? ServiceCharges.TransferGroup(payment.ServiceRequestId);
        var intent = await Platform.CreateAsync(
            new PlatformChargeRequest(
                payment.AmountCents,
                payment.Currency,
                ManualCapture: manualCapture,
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
