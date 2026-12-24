using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Services;

/// <summary>
/// The payment link of a booking the host entered (the payment step of the new-booking wizard, NF-74, E08/F01/US01/T05): the guest receives a
/// secure link to the checkout page of the booking site (<c>/book/{orgSlug}/booking/{id}?token=...</c>) and pays the balance with Stripe, on the
/// host's connected account, with no CasaZen fee. The page and its payment session are the ones of the public checkout
/// (<see cref="ICheckoutOutcomeService"/>); the payment is recorded by the payment webhook, without confirming or announcing the booking again.
/// </summary>
public interface IBookingPaymentLinkService
{
    Task EnsureAvailableAsync(Guid orgId, CancellationToken ct);

    /// <summary>
    /// Makes the link of the balance of a host booking of the caller's org and e-mails it to the guest: the PaymentIntent of the balance on the
    /// host's connected account (the open one is kept when its amount is still the balance, otherwise cancelled and replaced), a new 256-bit
    /// token whose SHA-256 replaces <see cref="Booking.CheckoutTokenHash"/> (so the previous link stops working), <see cref="Booking.PaymentLinkSentAt"/>
    /// and the arrangement <see cref="HostPaymentArrangement.PaymentLink"/>. The answer carries the link once, for the host to copy: the raw token
    /// is never stored.
    /// </summary>
    /// <exception cref="Exceptions.NotFoundException">The booking does not exist or is of another org (404).</exception>
    /// <exception cref="Exceptions.DomainRuleException">
    /// 422 <see cref="BookingPaymentLinkErrorCodes.Unavailable"/>: not a host booking, cancelled, nothing left to pay, a payment in progress, no
    /// Stripe account ready or no public site address.
    /// </exception>
    Task<BookingPaymentLink> CreateAsync(Guid bookingId, CancellationToken ct);

    Task<BookingPaymentLink> CreateAsync(Guid bookingId, BookingPaymentLinkOptions? options, CancellationToken ct) =>
        CreateAsync(bookingId, ct);

    Task<GuestStayBalance?> ReadGuestBalanceAsync(Guid orgId, Guid bookingId, CancellationToken ct);

    Task<GuestStayBalanceIntent> PrepareGuestBalanceAsync(Guid orgId, Guid bookingId, CancellationToken ct);
}

public sealed record BookingPaymentLinkOptions(decimal? Amount, string? Description, bool Reminder = false, bool Send = true)
{
    public const int DescriptionMaxLength = 120;

    // A reminder is a new e-mail to the guest: at most one every 12 hours, whoever sent the last link.
    public const int ReminderMinimumHoursBetween = 12;
}

public sealed record GuestStayBalance(decimal Amount, decimal Total, string Currency, bool CanPay, bool Deferred, bool Processing, bool External = false);
public sealed record GuestStayBalanceIntent(string ClientSecret, string StripeAccountId, decimal Amount);

/// <summary>A payment link made by <see cref="IBookingPaymentLinkService.CreateAsync"/>.</summary>
/// <param name="BookingId">The booking.</param>
/// <param name="Url">The link, given this once (the token in it is never stored).</param>
/// <param name="Amount">The balance the guest pays.</param>
/// <param name="Currency">The currency of the property (ISO code).</param>
/// <param name="SentAt">When the link was made (UTC).</param>
/// <param name="EmailQueued">The e-mail to the guest was queued (false when the guest has no address or e-mail is not configured).</param>
public sealed record BookingPaymentLink(Guid BookingId, string Url, decimal Amount, string Currency, DateTime SentAt, bool EmailQueued);

public static class BookingPaymentLinkErrorCodes
{
    public const string Unavailable = "payment_link_unavailable";

    public const string UnavailableMessageKey = "PaymentLinkUnavailable";

    public const string AmountInvalid = "payment_link_amount_invalid";

    public const string AmountInvalidMessageKey = "PaymentLinkAmountInvalid";

    public const string ReminderTooSoon = "payment_reminder_too_soon";

    public const string ReminderTooSoonMessageKey = "PaymentReminderTooSoon";
}

public static class HostPaymentLinks
{
    /// <summary>
    /// A booking whose guest pays a balance with a link: a booking the host entered (<see cref="BookingSource.Manual"/>) or a confirmed one of the
    /// booking site whose price was raised by an edit (<see cref="BookingSource.Direct"/>, E08/F02/US01/T01), with the arrangement
    /// <see cref="HostPaymentArrangement.PaymentLink"/>. Only these open the checkout page with a link of the host: a hold of the booking site
    /// (a booking that is not confirmed yet) never has the arrangement, so it keeps the checkout of the booking site.
    /// </summary>
    public static bool IsHostPaymentLink(Booking booking)
    {
        ArgumentNullException.ThrowIfNull(booking);

        return booking.Source is BookingSource.Manual or BookingSource.Direct
               && booking.HostPaymentArrangement == HostPaymentArrangement.PaymentLink;
    }

    public static decimal BalanceOf(Booking booking, IEnumerable<Payment> payments)
    {
        ArgumentNullException.ThrowIfNull(booking);
        ArgumentNullException.ThrowIfNull(payments);

        var paid = BookingListRules.PaidAmount(payments.Select(p => new BookingPaymentFact(p.Status, p.Amount, p.RefundedAmount)));
        return Math.Max(0m, booking.TotalPrice - paid);
    }

    public static Payment? OpenLinkPayment(IEnumerable<Payment> payments)
    {
        ArgumentNullException.ThrowIfNull(payments);

        return payments
            .Where(p => p.StripePaymentIntentId != null && p.Status is PaymentStatus.Pending or PaymentStatus.Failed)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefault();
    }

    public static CheckoutOutcomeState StateOf(Booking booking)
    {
        ArgumentNullException.ThrowIfNull(booking);

        if (booking.Status == BookingStatus.Cancelled)
            return CheckoutOutcomeState.Cancelled;

        if (booking.Payments.Any(p => p.Status == PaymentStatus.Processing))
            return CheckoutOutcomeState.PaymentProcessing;

        if (BalanceOf(booking, booking.Payments) <= 0m)
            return CheckoutOutcomeState.Confirmed;

        return OpenLinkPayment(booking.Payments)?.Status == PaymentStatus.Failed
            ? CheckoutOutcomeState.PaymentFailed
            : CheckoutOutcomeState.AwaitingPayment;
    }
}
