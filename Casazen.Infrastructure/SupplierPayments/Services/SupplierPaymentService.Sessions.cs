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
    public async Task<PublicServicePayment> GetPublicAsync(Guid paymentId, string token, CancellationToken cancellationToken = default)
    {
        var payment = await FindByLinkAsync(paymentId, token, cancellationToken);
        var context = await ReadContextAsync(payment, cancellationToken);
        var supplier = await ReadSupplierAsync(payment.SupplierOrgId, cancellationToken);

        var state = payment.Status switch
        {
            ServicePaymentStatus.Paid or ServicePaymentStatus.PartiallyRefunded or ServicePaymentStatus.Refunded => PublicServicePaymentState.Paid,
            ServicePaymentStatus.Processing or ServicePaymentStatus.NeedsReview => PublicServicePaymentState.Processing,

            ServicePaymentStatus.Held or ServicePaymentStatus.Released or ServicePaymentStatus.Disputed or ServicePaymentStatus.TransferFailed
                => PublicServicePaymentState.Paid,
            ServicePaymentStatus.Authorized => PublicServicePaymentState.Processing,
            ServicePaymentStatus.Requested or ServicePaymentStatus.Failed when supplier.CanReceivePayments => PublicServicePaymentState.Payable,
            _ => PublicServicePaymentState.Unavailable,
        };

        return new PublicServicePayment(
            payment.Id,
            context.SupplierName,
            context.ServiceName,
            context.PropertyName,
            context.CompletedAt,
            payment.AmountCents,
            payment.Currency.ToUpperInvariant(),
            ServiceRequestJson.ReadPriceLines(payment.LineItemsJson),
            state,
            payment.Status == ServicePaymentStatus.Failed,
            state == PublicServicePaymentState.Payable ? ValidUntil(payment) : null);
    }

    public async Task<ServicePaymentSession> CreatePublicSessionAsync(
        Guid paymentId,
        string token,
        CancellationToken cancellationToken = default)
    {
        var found = await FindByLinkAsync(paymentId, token, cancellationToken);
        return await OpenSessionAsync(found, token, hostOrgId: null, cancellationToken);
    }

    public async Task<ServicePaymentSession> CreateHostSessionAsync(
        Guid requestId,
        Guid hostOrgId,
        CancellationToken cancellationToken = default)
    {
        await PrepareHostAuthorizationAsync(requestId, hostOrgId, cancellationToken);
        var found = await db.ServiceRequestPayments
            .AsNoTracking()
            .Where(p => p.ServiceRequestId == requestId && p.PayerOrgId == hostOrgId && p.Status != ServicePaymentStatus.Canceled)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw PaymentNotFound();

        return await OpenSessionAsync(found, token: null, hostOrgId, cancellationToken);
    }

    private async Task<ServiceRequestPayment> FindByLinkAsync(Guid paymentId, string token, CancellationToken cancellationToken)
    {
        var payment = await db.ServiceRequestPayments
            .AsNoTracking()
            .Where(p => p.Id == paymentId)
            .FirstOrDefaultAsync(cancellationToken);

        if (payment is null || !LinkIsUsable(payment, token, Now()))
            throw LinkInvalid();

        return payment;
    }

    private async Task<ServicePaymentSession> OpenSessionAsync(
        ServiceRequestPayment found,
        string? token,
        Guid? hostOrgId,
        CancellationToken cancellationToken)
    {
        var requestId = found.ServiceRequestId;
        var paymentId = found.Id;
        await using var transaction = await LockAsync(requestId, cancellationToken);

        // Recheck the link or host and the funds model under the same lock for both charge paths.
        var payment = await db.ServiceRequestPayments
            .Where(p => p.Id == paymentId && p.ServiceRequestId == requestId)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw (token is null ? PaymentNotFound() : LinkInvalid());
        await db.Entry(payment).ReloadAsync(cancellationToken);

        if (token is not null && !LinkIsUsable(payment, token, Now()))
            throw LinkInvalid();
        if (hostOrgId is { } host && payment.PayerOrgId != host)
            throw PaymentNotFound();

        if (payment.FundsModel != found.FundsModel)
            throw NotPayable();

        var prepaymentStatus = payment is { FundsModel: ServiceFundsModel.PlatformHeld, PrepaidAtAcceptance: true, PayerKind: ServicePayerKind.Host }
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
        var intent = payment.FundsModel switch
        {
            ServiceFundsModel.DirectCharge => await DirectSessionIntentAsync(payment, supplier.AccountId!, now, cancellationToken),
            ServiceFundsModel.PlatformHeld => await HeldSessionIntentAsync(payment, now, prepaymentStatus == ServiceRequestStatus.Richiesto, cancellationToken),
            _ => throw NotPayable(),
        };

        // A payment already in progress must be recorded before reporting the conflict.
        if (intent is null)
        {
            payment.Status = ServicePaymentStatus.Processing;
            payment.UpdatedAt = now;
        }
        await SaveAsync(cancellationToken);
        await CommitAsync(transaction, cancellationToken);

        if (intent is null)
            throw InFlight();

        return new ServicePaymentSession(
            payment.Id,
            intent.ClientSecret ?? throw new PaymentProcessingException("Stripe returned a PaymentIntent without a client secret."),
            configuration["Stripe:PublishableKey"] ?? string.Empty,
            intent.Account,
            payment.AmountCents,
            payment.Currency.ToUpperInvariant());
    }

    private sealed record SessionIntent(string? ClientSecret, string? Account);

    private static Dictionary<string, string> SessionMetadata(ServiceRequestPayment payment) => new()
    {
        [ServiceCharges.PaymentMetadataKey] = payment.Id.ToString(),
        [ServiceCharges.RequestMetadataKey] = payment.ServiceRequestId.ToString(),
        [ServiceCharges.SupplierMetadataKey] = payment.SupplierOrgId.ToString(),
    };

    private async Task<SessionIntent?> DirectSessionIntentAsync(
        ServiceRequestPayment payment, string account, DateTime now, CancellationToken cancellationToken)
    {
        long? fee = payment.ApplicationFeeCents > 0 ? payment.ApplicationFeeCents : null;
        if (payment.StripePaymentIntentId is { } existingId)
        {
            var existingAccount = payment.ConnectedAccountId ?? account;
            var current = await ReadIntentAsync(existingId, existingAccount, cancellationToken);
            if (current is not null && ServiceCharges.IsPayable(current.Status))
            {
                if (Matches(current, payment, fee, existingAccount, account))
                    return new SessionIntent(current.ClientSecret, account);

                current = await gateway.CancelAsync(
                    existingId, existingAccount, ServiceCharges.CancellationIdempotencyKey(payment.Id, existingId), cancellationToken);
            }

            if (current is not null && current.Status != "canceled")
                return null;

            payment.StripePaymentIntentId = null;
        }

        payment.PaymentIntentCount++;
        var intent = await gateway.CreateAsync(
            new ServiceChargeIntentRequest(
                account,
                payment.AmountCents,
                payment.Currency,
                fee,
                SessionMetadata(payment),
                ServiceCharges.CreationIdempotencyKey(payment.Id, payment.PaymentIntentCount),
                $"Service request {payment.ServiceRequestId}"),
            cancellationToken);
        payment.StripePaymentIntentId = intent.Id;
        payment.ConnectedAccountId = account;
        payment.UpdatedAt = now;
        logger.LogInformation(
            "Payment {PaymentId} of request {RequestId}: payment intent {PaymentIntentId} created on {AccountId}",
            payment.Id, payment.ServiceRequestId, intent.Id, account);
        return new SessionIntent(intent.ClientSecret, account);
    }

    /// <summary>
    /// The PaymentIntent is still the right one: same amount, currency and commission as the payment, on the account the payment
    /// is charged on now (the supplier did not replace its Stripe account since).
    /// </summary>
    private static bool Matches(ServiceChargeIntent current, ServiceRequestPayment payment, long? fee, string intentAccount, string account) =>
        current.AmountCents == payment.AmountCents
        && string.Equals(current.Currency, payment.Currency, StringComparison.OrdinalIgnoreCase)
        && current.ApplicationFeeCents == fee
        && string.Equals(intentAccount, account, StringComparison.Ordinal);
}
