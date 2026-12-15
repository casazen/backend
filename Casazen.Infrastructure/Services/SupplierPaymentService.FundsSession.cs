using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The payer's session for the money CasaZen holds (SP-15c-b, <see cref="OpenHeldSessionAsync"/>): what a host pays for a completed job is a
/// PaymentIntent on the <b>platform</b>, charged at once (the work is done), carrying the transfer group of the request. Nothing is sent to
/// Stripe as a commission: CasaZen keeps its part when it transfers the rest. The session of a direct charge (SP-15a) is in
/// <c>.Sessions.cs</c> and is not changed; the model of a payment is fixed when it is created, so one or the other is chosen by reading it.
/// </summary>
public sealed partial class SupplierPaymentService
{
    /// <summary>
    /// The PaymentIntent of a payment held by CasaZen, created or reused under the payment lock of its request, as the session of
    /// <see cref="OpenSessionAsync"/> does for a direct charge: the payment is read again after the lock and the link (or the host) checked
    /// again; a PaymentIntent that is still payable and still the right amount is reused, one that is not is canceled and replaced; one that was
    /// paid or is in progress on Stripe is never replaced (the payment is shown as processing and the webhook settles it).
    /// </summary>
    private async Task<ServicePaymentSession> OpenHeldSessionAsync(
        Guid requestId,
        Guid paymentId,
        string? token,
        Guid? hostOrgId,
        CancellationToken cancellationToken)
    {
        ServicePaymentSession? session = null;
        DomainException? refusal = null;
        await using (var transaction = await LockAsync(requestId, cancellationToken))
        {
            var payment = await db.ServiceRequestPayments
                .Where(p => p.Id == paymentId && p.ServiceRequestId == requestId)
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw (token is null ? PaymentNotFound() : LinkInvalid());
            await db.Entry(payment).ReloadAsync(cancellationToken);

            if (token is not null && !LinkIsUsable(payment, token, Now()))
                throw LinkInvalid();
            if (hostOrgId is { } host && payment.PayerOrgId != host)
                throw PaymentNotFound();
            if (payment.FundsModel != ServiceFundsModel.PlatformHeld)
                throw NotPayable();
            var prepaymentStatus = payment is { PrepaidAtAcceptance: true, PayerKind: ServicePayerKind.Host }
                ? await ReadRequestStatusAsync(requestId, cancellationToken)
                : null;
            if (prepaymentStatus is ServiceRequestStatus.Annullato or ServiceRequestStatus.Rifiutato)
                throw NotPayable();

            switch (payment.Status)
            {
                case ServicePaymentStatus.Paid or ServicePaymentStatus.PartiallyRefunded or ServicePaymentStatus.Refunded or ServicePaymentStatus.Released:
                    throw AlreadyPaid();
                case ServicePaymentStatus.Processing
                    or ServicePaymentStatus.NeedsReview
                    or ServicePaymentStatus.Authorized
                    or ServicePaymentStatus.Held
                    or ServicePaymentStatus.Disputed
                    or ServicePaymentStatus.TransferFailed:
                    throw InFlight();
                case ServicePaymentStatus.Canceled:
                    throw NotPayable();
            }

            var supplier = await ReadSupplierAsync(payment.SupplierOrgId, cancellationToken);
            if (!supplier.CanReceivePayments)
                throw SupplierNotReady();

            var now = Now();
            PlatformCharge? intent = null;
            if (payment.StripePaymentIntentId is { } existingId)
            {
                var current = await ReadPlatformIntentAsync(existingId, cancellationToken);
                if (current is not null && ServiceCharges.IsPayable(current.Status))
                {
                    if (HeldIntentMatches(current, payment))
                    {
                        intent = current;
                    }
                    else
                    {
                        // The amount changed since (or it carries a fee it must not): that PaymentIntent is canceled and a new one made.
                        current = await Platform.CancelAsync(
                            existingId, ServiceCharges.CancellationIdempotencyKey(payment.Id, existingId), cancellationToken);
                    }
                }

                if (intent is null)
                {
                    if (current is null || current.Status == "canceled")
                    {
                        payment.StripePaymentIntentId = null;
                    }
                    else
                    {
                        // Paid or in progress on Stripe (a payment the webhook has not recorded yet): never a second PaymentIntent.
                        payment.Status = ServicePaymentStatus.Processing;
                        payment.UpdatedAt = now;
                        refusal = InFlight();
                    }
                }
            }

            if (refusal is null && intent is null)
                intent = await CreateHeldIntentAsync(payment, now, cancellationToken,
                    manualCapture: prepaymentStatus == ServiceRequestStatus.Richiesto);

            await SaveAsync(cancellationToken);
            await CommitAsync(transaction, cancellationToken);

            if (refusal is null)
            {
                session = new ServicePaymentSession(
                    payment.Id,
                    intent!.ClientSecret ?? throw new PaymentProcessingException("Stripe returned a PaymentIntent without a client secret."),
                    configuration["Stripe:PublishableKey"] ?? string.Empty,
                    StripeAccountId: null,
                    payment.AmountCents,
                    payment.Currency.ToUpperInvariant());
            }
        }

        if (refusal is not null)
            throw refusal;

        return session!;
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
                new Dictionary<string, string>
                {
                    [ServiceCharges.PaymentMetadataKey] = payment.Id.ToString(),
                    [ServiceCharges.RequestMetadataKey] = payment.ServiceRequestId.ToString(),
                    [ServiceCharges.SupplierMetadataKey] = payment.SupplierOrgId.ToString(),
                },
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
