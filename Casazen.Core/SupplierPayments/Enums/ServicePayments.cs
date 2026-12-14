namespace Casazen.Core.Entities.Enums;

public enum ServiceFundsModel
{
    /// <summary>
    /// The model of SP-15a: a <b>direct charge</b> on the supplier's own Stripe Express account with the commission as
    /// <c>application_fee_amount</c>; CasaZen holds no funds. Every payment created before SP-15c is one; the host's payments stay so
    /// until SP-15c-b moves them to <see cref="PlatformHeld"/>.
    /// </summary>
    DirectCharge = 0,

    /// <summary>
    /// The model of decision VT-D1: the PaymentIntent lives on the <b>platform</b> account (no <c>Stripe-Account</c>, no
    /// <c>application_fee_amount</c>), the card is blocked (<c>capture_method = manual</c>) and charged when the supplier accepts, CasaZen
    /// holds the money, and releases it to the supplier with a <c>Transfer</c> (<c>source_transaction</c>) minus its commission, or gives
    /// it back to the payer. The cycle is <c>Authorized → Held → Released</c> (or a refund).
    /// </summary>
    PlatformHeld = 1,
}

public enum ServicePayerKind
{
    Host = 0,

    Private = 1,
}

public enum ServicePaymentChannel
{
    Stripe = 0,

    Offline = 1,
}

/// <summary>
/// Where one refund of a service payment is (<see cref="ServiceRequestPaymentRefund.Status"/>, SP-15b). Stored as an integer:
/// append only, never renumber. Only a <see cref="Succeeded"/> refund counts in <see cref="ServiceRequestPayment.RefundedCents"/>
/// and in the <c>PartiallyRefunded</c> / <c>Refunded</c> status of the payment: the money is never shown as given back before
/// Stripe says so.
/// </summary>
public enum ServicePaymentRefundStatus
{
    /// <summary>
    /// Written before Stripe is called, so its number is part of the idempotency key of the Stripe request; Stripe has not
    /// confirmed it yet. The amount is reserved: it cannot be refunded twice.
    /// </summary>
    Pending = 0,

    Succeeded = 1,

    Failed = 2,

    Canceled = 3,

    RequiresAction = 4,
}

public enum ServicePaymentRefundOrigin
{
    Admin = 0,

    Stripe = 1,

    /// <summary>
    /// Made by CasaZen itself on a payment held by the platform (SP-15c-a): the money given back because the request was refused,
    /// cancelled or lapsed after the charge, or the decision of a dispute (SP-15c-c). The cancellation of a block is not a refund and
    /// has no row.
    /// </summary>
    System = 2,
}

/// <summary>
/// Where the payment of a service request is (<see cref="ServiceRequestPayment.Status"/>). Stored as an integer and serialized
/// by name: append only, never renumber. SP-15a creates a payment as <see cref="Requested"/>, drops it as
/// <see cref="Canceled"/> and records an offline one as <see cref="Paid"/>; the other states are reached by the Stripe webhook
/// and by the refunds of SP-15b.
/// </summary>
public enum ServicePaymentStatus
{
    Requested = 0,

    Processing = 1,

    Paid = 2,

    Failed = 3,

    Canceled = 4,

    PartiallyRefunded = 5,

    Refunded = 6,

    /// <summary>
    /// Stripe reported a payment that does not match what CasaZen asked for (another account, amount, currency or fee): never
    /// shown as paid, an admin decides (SP-15b).
    /// </summary>
    NeedsReview = 7,

    Authorized = 8,

    Held = 9,

    Released = 10,

    Disputed = 11,

    /// <summary>
    /// The transfer to the supplier was refused by Stripe: the money is still held, the release job tries again with a growing delay
    /// (Stripe does not retry a failed transfer by itself). Visible to the admin, never two transfers for one payment.
    /// </summary>
    TransferFailed = 12,
}
