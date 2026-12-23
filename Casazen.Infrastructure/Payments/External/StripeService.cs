using Microsoft.Extensions.Logging;
using Stripe;

namespace Casazen.Infrastructure.External;

public interface IStripeService
{
    Task<PaymentIntent> CreatePaymentIntentAsync(long amount, string currency, Dictionary<string, string> metadata);
    Task<PaymentIntent> CreateConnectedAccountPaymentIntentAsync(
        string connectedAccountId,
        long amountCents,
        string currency,
        Dictionary<string, string> metadata);

    /// <summary>
    /// Creates an on-session PaymentIntent on the connected account (direct charge, automatic payment methods), sent with
    /// <paramref name="idempotencyKey"/> so a retry gets the same PaymentIntent (rent installments, LT-06).
    /// </summary>
    Task<PaymentIntent> CreateConnectedAccountPaymentIntentAsync(
        string connectedAccountId,
        long amountCents,
        string currency,
        Dictionary<string, string> metadata,
        string idempotencyKey,
        string? description,
        CancellationToken cancellationToken = default);

    Task<PaymentIntent> CreateConnectedAuthorizationAsync(string connectedAccountId, long amountCents,
        string currency, Dictionary<string, string> metadata, string idempotencyKey, string description, CancellationToken ct) =>
        throw new NotSupportedException();

    Task<PaymentIntent> CaptureConnectedAuthorizationAsync(string connectedAccountId, string paymentIntentId,
        string idempotencyKey, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>
    /// Creates a refund of a PaymentIntent (BK-02). Direct charges live on the connected account, so the request carries
    /// its <c>Stripe-Account</c> header (<see cref="StripeRefundCreateRequest.ConnectedAccountId"/>); null only for a
    /// PaymentIntent of the platform account. Always sent with the idempotency key of the refund row.
    /// </summary>
    Task<Refund> CreateRefundAsync(StripeRefundCreateRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Refund>> ListRefundsAsync(
        string paymentIntentId,
        string? connectedAccountId,
        CancellationToken cancellationToken = default);

    Task<PaymentIntent> GetPaymentIntentAsync(
        string paymentIntentId,
        string? connectedAccountId,
        CancellationToken cancellationToken = default);

    Task<PaymentIntent> CancelPaymentIntentAsync(
        string paymentIntentId,
        string? connectedAccountId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<PaymentIntent> SetIntentCustomerAsync(string intentId, string account, string customerId, CancellationToken ct);

    Task<SetupIntent> GetSetupIntentAsync(
        string setupIntentId,
        string connectedAccountId,
        CancellationToken cancellationToken = default);

    Task<SetupIntent> CancelSetupIntentAsync(
        string setupIntentId,
        string connectedAccountId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task DetachPaymentMethodAsync(
        string paymentMethodId,
        string connectedAccountId,
        CancellationToken cancellationToken = default);

    Task<PaymentIntent> CreateConnectedAccountDepositIntentAsync(
        string connectedAccountId,
        long amountCents,
        string currency,
        Dictionary<string, string> metadata,
        string? customerEmail,
        string? customerName);

    Task<SetupIntent> CreateConnectedAccountSetupIntentAsync(
        string connectedAccountId,
        Dictionary<string, string> metadata,
        string? customerEmail = null,
        string? customerName = null);

    /// <summary>
    /// Deferred charge (BK-08): creates and confirms <b>off-session</b> a PaymentIntent on the connected account with the
    /// customer's saved payment method (<c>off_session=true</c>, <c>confirm=true</c>). A payment that needs the guest
    /// (authentication required, card declined) makes Stripe answer 402: a <see cref="StripeException"/> whose
    /// <see cref="StripeError.PaymentIntent"/> is the PaymentIntent left in <c>requires_payment_method</c>.
    /// </summary>
    Task<PaymentIntent> ChargePaymentMethodAsync(
        string connectedAccountId,
        string customerId,
        string paymentMethodId,
        long amountCents,
        string currency,
        Dictionary<string, string> metadata,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<PaymentIntent> ConfirmPaymentIntentOffSessionAsync(
        string paymentIntentId,
        string connectedAccountId,
        string paymentMethodId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PaymentIntent>> ListCustomerPaymentIntentsAsync(
        string customerId,
        string connectedAccountId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The balance transaction of the latest charge of a PaymentIntent (FIS-05, E06/F04/US01/T02): the commission Stripe kept, the net credited, the
    /// currency of the balance and the day the funds are available. The intent is read with <c>latest_charge.balance_transaction</c> expanded, with the
    /// <c>Stripe-Account</c> header of a direct charge (<paramref name="connectedAccountId"/>) and without it for an intent on the platform (null), as the
    /// refunds choose. <c>null</c> while the charge has no balance transaction yet (or the intent has no charge).
    /// </summary>
    Task<StripeBalanceTransactionInfo?> GetChargeBalanceTransactionAsync(
        string paymentIntentId,
        string? connectedAccountId,
        CancellationToken cancellationToken = default);
}

/// <summary>The figures of a Stripe balance transaction, in minor units of <paramref name="Currency"/>.</summary>
/// <param name="Id">The balance transaction (<c>txn_…</c>).</param>
/// <param name="FeeMinor">The fees Stripe kept.</param>
/// <param name="NetMinor">What was credited after the fees.</param>
/// <param name="Currency">The currency of the balance (lower case, as Stripe writes it).</param>
/// <param name="AvailableOnUtc">The day the funds become available.</param>
public sealed record StripeBalanceTransactionInfo(string Id, long FeeMinor, long NetMinor, string Currency, DateTime AvailableOnUtc);

/// <summary>Refund of <paramref name="AmountCents"/> of <paramref name="PaymentIntentId"/>.</summary>
/// <param name="PaymentIntentId">PaymentIntent to refund.</param>
/// <param name="AmountCents">
/// Amount in cents of the currency of the PaymentIntent (the one of the property, EUR or CHF): Stripe refunds in the currency of the
/// charge and takes no currency here, so the amount is always the one of the payment it refunds.
/// </param>
/// <param name="ConnectedAccountId">Account the PaymentIntent was created on (direct charge); null for the platform.</param>
/// <param name="IdempotencyKey">Stable key of the refund row: a retry returns the same Stripe refund.</param>
/// <param name="Metadata">Ids that let the webhooks find the refund row (<c>paymentRefundId</c>, <c>paymentId</c>, …).</param>
public sealed record StripeRefundCreateRequest(
    string PaymentIntentId,
    string? ConnectedAccountId,
    long AmountCents,
    string IdempotencyKey,
    IReadOnlyDictionary<string, string> Metadata);

/// <summary>
/// Stripe calls of the booking payments. Requests go through <see cref="IStripeClient"/>: the global client configured
/// from <c>Stripe:SecretKey</c> at startup, or the one passed in (tests check the path, the options and the
/// <c>Stripe-Account</c> / idempotency headers on a mocked client).
/// </summary>
public class StripeService(ILogger<StripeService> logger, IStripeClient? stripeClient = null) : IStripeService
{
    private IStripeClient Client => stripeClient ?? StripeConfiguration.StripeClient;

    public async Task<PaymentIntent> CreatePaymentIntentAsync(long amount, string currency, Dictionary<string, string> metadata)
    {
        try
        {
            var options = new PaymentIntentCreateOptions
            {
                Amount = amount,
                Currency = currency,
                Metadata = metadata
            };

            var service = new PaymentIntentService(Client);
            var paymentIntent = await service.CreateAsync(options);
            logger.LogInformation("Payment intent created: {PaymentIntentId}", paymentIntent.Id);
            return paymentIntent;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating payment intent");
            throw;
        }
    }

    public async Task<PaymentIntent> CreateConnectedAccountPaymentIntentAsync(
        string connectedAccountId,
        long amountCents,
        string currency,
        Dictionary<string, string> metadata)
    {
        try
        {
            var options = new PaymentIntentCreateOptions
            {
                Amount = amountCents,
                Currency = currency,
                Metadata = metadata,
                // Direct booking (PO 2026-10-08): no platform application fee. Left unset (not an explicit 0) so the
                // parameter is omitted; Stripe processing fees stay on the host's connected account. Supplier jobs use
                // Marketplace:CommissionPercent (3.5%) as ApplicationFeeAmount on a separate charge path.
                AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions
                {
                    Enabled = true,
                },
            };

            var requestOptions = new RequestOptions { StripeAccount = connectedAccountId };
            var service = new PaymentIntentService(Client);
            var paymentIntent = await service.CreateAsync(options, requestOptions);
            logger.LogInformation(
                "Connected-account payment intent created: {PaymentIntentId} on {AccountId}",
                paymentIntent.Id,
                connectedAccountId);
            return paymentIntent;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating connected-account payment intent for {AccountId}", connectedAccountId);
            throw;
        }
    }

    public async Task<PaymentIntent> CreateConnectedAccountPaymentIntentAsync(
        string connectedAccountId,
        long amountCents,
        string currency,
        Dictionary<string, string> metadata,
        string idempotencyKey,
        string? description,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectedAccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        var options = new PaymentIntentCreateOptions
        {
            Amount = amountCents,
            Currency = currency,
            Metadata = metadata,
            Description = description,
            AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions { Enabled = true },
        };

        var paymentIntent = await new PaymentIntentService(Client).CreateAsync(
            options,
            RequestOptionsFor(connectedAccountId, idempotencyKey),
            cancellationToken);
        logger.LogInformation(
            "Connected-account payment intent created: {PaymentIntentId} on {AccountId}",
            paymentIntent.Id,
            connectedAccountId);
        return paymentIntent;
    }

    public async Task<Refund> CreateRefundAsync(StripeRefundCreateRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.IdempotencyKey);

        // Direct charge on the connected account: the refund is created there (Stripe-Account header) and paid from
        // that account's balance. No reverse_transfer (there is no transfer to reverse) and no refund_application_fee
        // (the checkout takes no application fee): see docs/documentazione-tecnica.md#9-pagamenti-fiscalità-e-abbonamenti.
        var options = new RefundCreateOptions
        {
            PaymentIntent = request.PaymentIntentId,
            Amount = request.AmountCents,
            Metadata = new Dictionary<string, string>(request.Metadata),
        };

        var refund = await new RefundService(Client).CreateAsync(
            options,
            RequestOptionsFor(request.ConnectedAccountId, request.IdempotencyKey),
            cancellationToken);
        logger.LogInformation(
            "Refund {RefundId} created for {PaymentIntentId} on {AccountId}: {Status}",
            refund.Id,
            request.PaymentIntentId,
            request.ConnectedAccountId ?? "platform",
            refund.Status);
        return refund;
    }

    public async Task<IReadOnlyList<Refund>> ListRefundsAsync(
        string paymentIntentId,
        string? connectedAccountId,
        CancellationToken cancellationToken = default)
    {
        var refunds = new List<Refund>();
        var options = new RefundListOptions { PaymentIntent = paymentIntentId, Limit = 100 };
        await foreach (var refund in new RefundService(Client)
                           .ListAutoPagingAsync(options, RequestOptionsFor(connectedAccountId), cancellationToken))
        {
            refunds.Add(refund);
        }

        return refunds;
    }

    public Task<PaymentIntent> GetPaymentIntentAsync(
        string paymentIntentId,
        string? connectedAccountId,
        CancellationToken cancellationToken = default) =>
        new PaymentIntentService(Client).GetAsync(
            paymentIntentId,
            options: null,
            RequestOptionsFor(connectedAccountId),
            cancellationToken);

    public Task<PaymentIntent> CreateConnectedAuthorizationAsync(string connectedAccountId, long amountCents,
        string currency, Dictionary<string, string> metadata, string idempotencyKey, string description, CancellationToken ct) =>
        new PaymentIntentService(Client).CreateAsync(new PaymentIntentCreateOptions
        {
            Amount = amountCents,
            Currency = currency,
            Metadata = metadata,
            Description = description,
            CaptureMethod = "manual",
            AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions { Enabled = true, AllowRedirects = "never" },
        }, RequestOptionsFor(connectedAccountId, idempotencyKey), ct);

    public Task<PaymentIntent> CaptureConnectedAuthorizationAsync(string connectedAccountId, string paymentIntentId,
        string idempotencyKey, CancellationToken ct) =>
        new PaymentIntentService(Client).CaptureAsync(paymentIntentId, new PaymentIntentCaptureOptions(),
            RequestOptionsFor(connectedAccountId, idempotencyKey), ct);

    public async Task<PaymentIntent> CancelPaymentIntentAsync(
        string paymentIntentId,
        string? connectedAccountId,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var paymentIntent = await new PaymentIntentService(Client).CancelAsync(
            paymentIntentId,
            new PaymentIntentCancelOptions { CancellationReason = "abandoned" },
            RequestOptionsFor(connectedAccountId, idempotencyKey),
            cancellationToken);
        logger.LogInformation(
            "Payment intent {PaymentIntentId} canceled on {AccountId}",
            paymentIntentId,
            connectedAccountId ?? "platform");
        return paymentIntent;
    }

    public Task<PaymentIntent> SetIntentCustomerAsync(string intentId, string account, string customerId, CancellationToken ct) =>
        new PaymentIntentService(Client).UpdateAsync(intentId, new PaymentIntentUpdateOptions { Customer = customerId },
            RequestOptionsFor(account, $"recovery-customer:{intentId}:{customerId}"), ct);

    public Task<SetupIntent> GetSetupIntentAsync(
        string setupIntentId,
        string connectedAccountId,
        CancellationToken cancellationToken = default) =>
        new SetupIntentService(Client).GetAsync(
            setupIntentId,
            new SetupIntentGetOptions { Expand = ["payment_method"] },
            RequestOptionsFor(connectedAccountId),
            cancellationToken);

    public async Task<SetupIntent> CancelSetupIntentAsync(
        string setupIntentId,
        string connectedAccountId,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var setupIntent = await new SetupIntentService(Client).CancelAsync(
            setupIntentId,
            new SetupIntentCancelOptions { CancellationReason = "abandoned" },
            RequestOptionsFor(connectedAccountId, idempotencyKey),
            cancellationToken);
        logger.LogInformation("Setup intent {SetupIntentId} canceled on {AccountId}", setupIntentId, connectedAccountId);
        return setupIntent;
    }

    public async Task DetachPaymentMethodAsync(
        string paymentMethodId,
        string connectedAccountId,
        CancellationToken cancellationToken = default)
    {
        await new PaymentMethodService(Client).DetachAsync(
            paymentMethodId,
            options: null,
            RequestOptionsFor(connectedAccountId),
            cancellationToken);
        logger.LogInformation("Payment method {PaymentMethodId} detached on {AccountId}", paymentMethodId, connectedAccountId);
    }

    public async Task<StripeBalanceTransactionInfo?> GetChargeBalanceTransactionAsync(
        string paymentIntentId,
        string? connectedAccountId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentIntentId);

        var intent = await new PaymentIntentService(Client).GetAsync(
            paymentIntentId,
            new PaymentIntentGetOptions { Expand = ["latest_charge.balance_transaction"] },
            RequestOptionsFor(connectedAccountId),
            cancellationToken);

        var transaction = intent.LatestCharge?.BalanceTransaction;
        if (transaction is null || string.IsNullOrWhiteSpace(transaction.Id) || string.IsNullOrWhiteSpace(transaction.Currency))
            return null;

        return new StripeBalanceTransactionInfo(
            transaction.Id,
            transaction.Fee,
            transaction.Net,
            transaction.Currency,
            DateTime.SpecifyKind(transaction.AvailableOn, DateTimeKind.Utc));
    }

    private static RequestOptions RequestOptionsFor(string? connectedAccountId, string? idempotencyKey = null) => new()
    {
        StripeAccount = string.IsNullOrWhiteSpace(connectedAccountId) ? null : connectedAccountId,
        IdempotencyKey = idempotencyKey,
    };

    public async Task<PaymentIntent> CreateConnectedAccountDepositIntentAsync(
        string connectedAccountId,
        long amountCents,
        string currency,
        Dictionary<string, string> metadata,
        string? customerEmail,
        string? customerName)
    {
        var requestOptions = new RequestOptions { StripeAccount = connectedAccountId };
        var customerId = await CreateConnectedAccountCustomerAsync(
            connectedAccountId, requestOptions, customerEmail, customerName, metadata);
        var paymentIntent = await new PaymentIntentService(Client).CreateAsync(
            new PaymentIntentCreateOptions
            {
                Amount = amountCents,
                Currency = currency,
                Customer = customerId,
                Metadata = metadata,
                // The balance is charged with the guest away: only a card, authorised now for the later charge too.
                PaymentMethodTypes = ["card"],
                SetupFutureUsage = "off_session",
            },
            requestOptions);
        logger.LogInformation(
            "Connected-account deposit intent created: {PaymentIntentId} on {AccountId}", paymentIntent.Id, connectedAccountId);
        return paymentIntent;
    }

    public async Task<SetupIntent> CreateConnectedAccountSetupIntentAsync(
        string connectedAccountId,
        Dictionary<string, string> metadata,
        string? customerEmail = null,
        string? customerName = null)
    {
        try
        {
            var requestOptions = new RequestOptions { StripeAccount = connectedAccountId };
            var customerId = await CreateConnectedAccountCustomerAsync(
                connectedAccountId,
                requestOptions,
                customerEmail,
                customerName,
                metadata);
            var options = new SetupIntentCreateOptions
            {
                Customer = customerId,
                Metadata = metadata,
                Usage = "off_session",
            };
            if (metadata.GetValueOrDefault("kind") == Services.OnSiteCardGuarantee.Kind)
                options.PaymentMethodTypes = ["card"];
            else
                options.AutomaticPaymentMethods = new SetupIntentAutomaticPaymentMethodsOptions { Enabled = true };

            var service = new SetupIntentService(Client);
            var setupIntent = await service.CreateAsync(options, requestOptions);
            logger.LogInformation(
                "Connected-account setup intent created: {SetupIntentId} on {AccountId}",
                setupIntent.Id,
                connectedAccountId);
            return setupIntent;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating connected-account setup intent for {AccountId}", connectedAccountId);
            throw;
        }
    }

    private async Task<string> CreateConnectedAccountCustomerAsync(
        string connectedAccountId,
        RequestOptions requestOptions,
        string? customerEmail,
        string? customerName,
        Dictionary<string, string> metadata)
    {
        var options = new CustomerCreateOptions
        {
            Email = string.IsNullOrWhiteSpace(customerEmail) ? null : customerEmail.Trim(),
            Name = string.IsNullOrWhiteSpace(customerName) ? null : customerName.Trim(),
            Metadata = metadata,
        };

        var service = new CustomerService(Client);
        var customer = await service.CreateAsync(options, requestOptions);
        logger.LogInformation(
            "Connected-account customer created: {CustomerId} on {AccountId}",
            customer.Id,
            connectedAccountId);
        return customer.Id;
    }

    /// <remarks>
    /// Parameters (Stripe.net 50.1, API 2025-12-15.clover; checked in the Stripe documentation):
    /// <list type="bullet">
    /// <item><c>off_session=true</c> with <c>confirm=true</c>: the guest is not in the checkout. When the issuer asks for
    /// authentication Stripe does not leave the PaymentIntent in <c>requires_action</c>: it fails the attempt (402,
    /// <c>authentication_required</c>, status <c>requires_payment_method</c>) and the guest completes it on-session from
    /// the link of the email, with the same PaymentIntent.</item>
    /// <item>No <c>error_on_requires_action</c>: since API 2023-08-16 PaymentIntents use automatic payment methods by
    /// default, and Stripe accepts that flag only with explicit <c>payment_method_types</c>; listing them (e.g. only
    /// <c>card</c>) would refuse the other methods the SetupIntent may have saved (SEPA Debit). With
    /// <c>off_session=true</c> it adds nothing: an authentication request already fails the attempt. A
    /// <c>requires_action</c> answer is still handled as "the guest must act".</item>
    /// <item>No <c>return_url</c>: Stripe requires it on confirmation only when <c>off_session</c> is not true (redirect
    /// methods); nobody is redirected off-session.</item>
    /// </list>
    /// </remarks>
    public async Task<PaymentIntent> ChargePaymentMethodAsync(
        string connectedAccountId,
        string customerId,
        string paymentMethodId,
        long amountCents,
        string currency,
        Dictionary<string, string> metadata,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectedAccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(customerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentMethodId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        var options = new PaymentIntentCreateOptions
        {
            Amount = amountCents,
            Currency = currency,
            Customer = customerId,
            PaymentMethod = paymentMethodId,
            ConfirmationMethod = "automatic",
            Confirm = true,
            OffSession = true,
            Metadata = metadata,
        };

        var paymentIntent = await new PaymentIntentService(Client).CreateAsync(
            options,
            RequestOptionsFor(connectedAccountId, idempotencyKey),
            cancellationToken);
        logger.LogInformation(
            "Off-session payment intent {PaymentIntentId} created on {AccountId}: {Status}",
            paymentIntent.Id,
            connectedAccountId,
            paymentIntent.Status);
        return paymentIntent;
    }

    public async Task<PaymentIntent> ConfirmPaymentIntentOffSessionAsync(
        string paymentIntentId,
        string connectedAccountId,
        string paymentMethodId,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentIntentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectedAccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentMethodId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        var paymentIntent = await new PaymentIntentService(Client).ConfirmAsync(
            paymentIntentId,
            new PaymentIntentConfirmOptions { PaymentMethod = paymentMethodId, OffSession = true },
            RequestOptionsFor(connectedAccountId, idempotencyKey),
            cancellationToken);
        logger.LogInformation(
            "Off-session payment intent {PaymentIntentId} confirmed again on {AccountId}: {Status}",
            paymentIntent.Id,
            connectedAccountId,
            paymentIntent.Status);
        return paymentIntent;
    }

    public async Task<IReadOnlyList<PaymentIntent>> ListCustomerPaymentIntentsAsync(
        string customerId,
        string connectedAccountId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(customerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectedAccountId);

        var list = await new PaymentIntentService(Client).ListAsync(
            new PaymentIntentListOptions { Customer = customerId, Limit = 100 },
            RequestOptionsFor(connectedAccountId),
            cancellationToken);
        return list.Data;
    }
}
