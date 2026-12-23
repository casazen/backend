using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="IBookingPaymentLinkService"/>
/// <remarks>
/// <list type="bullet">
/// <item><b>Once, in order.</b> The link is made under the booking's payment lock (<c>BookingPayment</c>, the one of "Registra incasso"): the
/// balance, the PaymentIntent and the token are decided one request at a time, so a double click never opens two payments of the same balance
/// and a receipt recorded at the same time is counted.</item>
/// <item><b>One payable PaymentIntent.</b> The open PaymentIntent of the previous link is kept when its amount is still the balance (only the token
/// changes) and cancelled on Stripe otherwise; one that is being paid or was paid stops the new link (the webhook records it). The new one is a
/// direct charge on the host's connected account with no application fee (bookings carry no CasaZen fee), created with an idempotency key
/// and the metadata of the checkout (<c>kind = direct-booking</c>), so the payment webhook settles it like a checkout payment: on a confirmed
/// booking it only records the payment as completed (<see cref="CheckoutPaymentSettlementService"/>).</item>
/// <item><b>The token</b>: 256 random bits in the link, only its SHA-256 in <see cref="Booking.CheckoutTokenHash"/>: the previous link stops
/// working, and a token opens only the booking it was made for.</item>
/// <item><b>The e-mail</b> to the guest (<see cref="EmailTemplates.BookingPaymentLink"/>, Italian and English texts, every value HTML-encoded) is
/// queued on Hangfire after the commit; the logs carry ids only.</item>
/// </list>
/// </remarks>
public sealed class BookingPaymentLinkService(
    AppDbContext db,
    IStripeService stripeService,
    IEmailQueue emailQueue,
    PublicSiteLinks links,
    ILogger<BookingPaymentLinkService> logger,
    TimeProvider? timeProvider = null,
    IGuestEmailBrandingProvider? emailBranding = null,
    IGuestEmailLanguageProvider? emailLanguage = null) : IBookingPaymentLinkService
{
    internal const string PaymentDescription = "Payment link of a host booking";
    internal const string GuestPaymentDescription = "Guest portal stay balance";

    internal const string CheckoutPaymentKind = "direct-booking";

    private static readonly HashSet<string> PayableIntentStatuses = new(StringComparer.Ordinal)
    {
        "requires_payment_method",
        "requires_confirmation",
        "requires_action",
    };

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task EnsureAvailableAsync(Guid orgId, CancellationToken ct)
    {
        var org = await db.Orgs
            .AsNoTracking()
            .Where(o => o.Id == orgId)
            .Select(o => new { o.Slug, o.StripeConnectedAccountId, o.ConnectChargesEnabled })
            .FirstOrDefaultAsync(ct);
        if (org is null
            || !Org.AcceptsDirectPayments(org.StripeConnectedAccountId, org.ConnectChargesEnabled)
            || string.IsNullOrWhiteSpace(org.Slug)
            || !links.IsConfigured)
        {
            throw Unavailable();
        }
    }

    public Task<BookingPaymentLink> CreateAsync(Guid bookingId, CancellationToken ct) => CreateAsync(bookingId, null, ct);

    public async Task<BookingPaymentLink> CreateAsync(Guid bookingId, BookingPaymentLinkOptions? options, CancellationToken ct)
    {
        if (!await db.Bookings.AsNoTracking().AnyAsync(b => b.Id == bookingId, ct))
            throw NotFound();

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.BookingPayment, bookingId.ToString("N")));

        var booking = await db.Bookings
            .Include(b => b.Property)
            .Include(b => b.Org)
            .Include(b => b.Guest)
            .Include(b => b.Payments)
            .FirstOrDefaultAsync(b => b.Id == bookingId, ct)
            ?? throw NotFound();

        var linkable = booking.Source == BookingSource.Manual
                       || (booking.Source == BookingSource.Direct && booking.Status is BookingStatus.Confirmed or BookingStatus.CheckedIn);
        if (!linkable || booking.Status == BookingStatus.Cancelled)
            throw Unavailable();

        // A reminder is refused before anything else is checked: the guest got a link a short while ago, whatever else changed since.
        if (options?.Reminder == true && booking.PaymentLinkSentAt is { } last
            && _clock.GetUtcNow().UtcDateTime - last < TimeSpan.FromHours(BookingPaymentLinkOptions.ReminderMinimumHoursBetween))
        {
            throw new DomainTooManyRequestsException(
                BookingPaymentLinkErrorCodes.ReminderTooSoon, BookingPaymentLinkErrorCodes.ReminderTooSoonMessageKey,
                BookingPaymentLinkOptions.ReminderMinimumHoursBetween);
        }

        if (booking.Source == BookingSource.Direct && booking.PaymentOption == PaymentOption.OnCancellationDeadline)
        {
            var deferred = DeferredCharges.FindPayment(booking, booking.Payments);
            if (deferred is null || !DeferredCharges.IsCollected(deferred.Status))
                throw Unavailable();
        }

        var org = booking.Org;
        if (!org.CanTakeDirectPayments || string.IsNullOrWhiteSpace(org.Slug) || !links.IsConfigured)
            throw Unavailable();

        if (booking.Payments.Any(p => p.Status == PaymentStatus.Processing))
            throw Unavailable();

        var balance = HostPaymentLinks.BalanceOf(booking, booking.Payments);
        if (balance <= 0m)
            throw Unavailable();
        // A part of the balance (a deposit, an extra) is asked for on its own; never more than what is still due.
        if (options?.Amount is { } part)
        {
            if (part <= 0m || part > balance || decimal.Round(part, 2) != part)
                throw new DomainRuleException(BookingPaymentLinkErrorCodes.AmountInvalid, BookingPaymentLinkErrorCodes.AmountInvalidMessageKey, balance);
            balance = part;
        }
        var reason = string.IsNullOrWhiteSpace(options?.Description) ? null : options.Description.Trim();

        var currency = StayCurrency.ForProperty(booking.Property);
        var now = _clock.GetUtcNow().UtcDateTime;
        var prepared = await PrepareIntentAsync(booking, balance, now, fromGuestPortal: false, ct);

        var token = CheckoutOutcomes.NewToken();
        booking.CheckoutTokenHash = CheckoutOutcomes.HashToken(token);
        booking.PaymentLinkSentAt = now;
        booking.HostPaymentArrangement = HostPaymentArrangement.PaymentLink;
        booking.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        var url = links.CheckoutOutcome(org.Slug!, booking.Id, token);
        var queued = options?.Send != false && await QueueEmailAsync(booking, balance, currency, url, reason);
        logger.LogInformation(
            "Payment link of booking {BookingId} made on payment {PaymentId} (e-mail queued: {Queued})", booking.Id, prepared.Payment.Id, queued);
        return new BookingPaymentLink(booking.Id, url, balance, currency, now, queued);
    }

    public async Task<GuestStayBalance?> ReadGuestBalanceAsync(Guid orgId, Guid bookingId, CancellationToken ct)
    {
        var booking = await ForGuestStay(orgId, bookingId).AsNoTracking().SingleOrDefaultAsync(ct);
        return booking is null ? null : (await GuestBalanceAsync(booking, ct)).Balance;
    }

    public async Task<GuestStayBalanceIntent> PrepareGuestBalanceAsync(Guid orgId, Guid bookingId, CancellationToken ct)
    {
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct,
            (PostgresAdvisoryLocks.Scope.BookingCancellation, bookingId.ToString("N")),
            (PostgresAdvisoryLocks.Scope.BookingPayment, bookingId.ToString("N")));
        var booking = await ForGuestStay(orgId, bookingId).SingleOrDefaultAsync(ct) ?? throw NotFound();
        var (balance, retryDeferred) = await GuestBalanceAsync(booking, ct);
        if (!balance.CanPay)
            throw Unavailable();
        if (retryDeferred)
            return await ResumeDeferredBalanceAsync(booking, balance.Amount, ct);

        var prepared = await PrepareIntentAsync(booking, balance.Amount, _clock.GetUtcNow().UtcDateTime, fromGuestPortal: true, ct);
        if (string.IsNullOrWhiteSpace(prepared.Intent.ClientSecret))
            throw Unavailable();
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        return new GuestStayBalanceIntent(prepared.Intent.ClientSecret, booking.Org.StripeConnectedAccountId!, balance.Amount);
    }

    private async Task<GuestStayBalanceIntent> ResumeDeferredBalanceAsync(Booking booking, decimal amount, CancellationToken ct)
    {
        var payment = DeferredCharges.FindPayment(booking, booking.Payments);
        var account = payment?.StripeAccountId ?? booking.Org.StripeConnectedAccountId;
        if (payment is null || PaymentRefundService.PaymentIntentIdOf(payment) is not { } intentId
            || string.IsNullOrWhiteSpace(account))
            throw Unavailable();

        // The deadline job retries this same intent, so opening it on-session cannot create a second charge.
        var intent = await stripeService.GetPaymentIntentAsync(intentId, account, ct);
        if (intent.Status is null || !PayableIntentStatuses.Contains(intent.Status)
            || intent.Amount != (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero)
            || string.IsNullOrWhiteSpace(intent.ClientSecret))
            throw Unavailable();

        return new GuestStayBalanceIntent(intent.ClientSecret, account, amount);
    }

    private IQueryable<Booking> ForGuestStay(Guid orgId, Guid bookingId) =>
        db.Bookings.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(b => b.OrgId == orgId && b.Id == bookingId)
            .Include(b => b.Property)
            .Include(b => b.Org)
            .Include(b => b.Payments);

    private async Task<(GuestStayBalance Balance, bool RetryDeferred)> GuestBalanceAsync(Booking booking, CancellationToken ct)
    {
        var currency = StayCurrency.ForProperty(booking.Property);
        if (booking.Source != BookingSource.Direct || booking.Status == BookingStatus.Cancelled)
            return (new GuestStayBalance(0m, 0m, currency, false, false, false), false);

        // The Octorate booking engine also maps to Direct, but CasaZen never collects an imported stay.
        if (!string.IsNullOrWhiteSpace(booking.OctorateReservationId)
            && !await db.OctorateBookingSyncs.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
                .AnyAsync(s => s.BookingId == booking.Id && s.OrgId == booking.OrgId, ct))
            return (new GuestStayBalance(0m, 0m, currency, false, false, false, External: true), false);

        var amount = HostPaymentLinks.BalanceOf(booking, booking.Payments);
        var deferredPayment = DeferredCharges.FindPayment(booking, booking.Payments);
        var deferred = amount > 0m && booking.PaymentOption == PaymentOption.OnCancellationDeadline
            && (deferredPayment is null || !DeferredCharges.IsCollected(deferredPayment.Status));
        var retry = deferred && deferredPayment is not null
            && DeferredCharges.AwaitsGuestPayment(booking)
            && PaymentRefundService.PaymentIntentIdOf(deferredPayment) is not null;
        var processing = amount > 0m && booking.Payments.Any(p => p.Status == PaymentStatus.Processing);
        var canPay = amount > 0m && (!deferred || retry) && !processing && booking.Org.CanTakeDirectPayments
            && booking.PaymentOption != PaymentOption.OnSite
            && booking.NoShowAt is null && booking.Status is BookingStatus.Confirmed or BookingStatus.CheckedIn;
        return (new GuestStayBalance(amount, booking.TotalPrice, currency, canPay, deferred && !retry, processing), retry);
    }

    private async Task<(Payment Payment, Stripe.PaymentIntent Intent)> PrepareIntentAsync(
        Booking booking, decimal balance, DateTime now, bool fromGuestPortal, CancellationToken ct)
    {
        var account = booking.Org.StripeConnectedAccountId!;
        var currency = StayCurrency.ForProperty(booking.Property);
        var amountCents = (long)Math.Round(balance * 100m, MidpointRounding.AwayFromZero);

        var open = await KeepOrReplaceOpenIntentAsync(booking, account, amountCents, now, ct);
        if (open is { } existing)
        {
            if (fromGuestPortal && existing.Payment.Description != PaymentDescription)
                existing.Payment.Description = GuestPaymentDescription;
            return existing;
        }

        var description = fromGuestPortal ? GuestPaymentDescription : PaymentDescription;
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            BookingId = booking.Id,
            OrgId = booking.OrgId,
            Amount = balance,
            Status = PaymentStatus.Pending,
            Method = PaymentMethod.CreditCard,
            StripeAccountId = account,
            Description = description,
            CreatedAt = now,
            UpdatedAt = now,
        };

        Stripe.PaymentIntent intent;
        try
        {
            intent = await stripeService.CreateConnectedAccountPaymentIntentAsync(
                account,
                amountCents,
                StayCurrency.ForStripe(currency),
                MetadataOf(booking, fromGuestPortal),
                $"payment-link:{booking.Id:N}:{payment.Id:N}",
                description,
                ct);
        }
        catch (Stripe.StripeException ex)
        {
            logger.LogError(ex, "Payment link of booking {BookingId}: Stripe did not create the PaymentIntent", booking.Id);
            throw new PaymentProcessingException("Payment link initialization failed", ex);
        }

        if (OnSiteCardGuarantee.IsGuaranteed(booking))
        {
            // A host link replaces the open on-site balance. Never leave a second collectible cash row.
            foreach (var cash in booking.Payments.Where(p => p.Status == PaymentStatus.Pending
                         && p.Method == PaymentMethod.CashOnArrival && string.IsNullOrEmpty(p.TransactionId)))
            {
                cash.Status = PaymentStatus.Canceled;
                cash.UpdatedAt = now;
            }
        }
        payment.TransactionId = intent.Id;
        payment.StripePaymentIntentId = intent.Id;
        db.Payments.Add(payment);
        return (payment, intent);
    }

    /// <summary>
    /// The open PaymentIntent of a previous link that is still payable for exactly <paramref name="amountCents"/> on <paramref name="account"/>
    /// (kept, back to pending); every other open one is cancelled on Stripe. <c>null</c> when none is kept.
    /// </summary>
    /// <exception cref="DomainRuleException">A PaymentIntent of the booking is being paid or was paid: the webhook records it.</exception>
    private async Task<(Payment Payment, Stripe.PaymentIntent Intent)?> KeepOrReplaceOpenIntentAsync(
        Booking booking,
        string account,
        long amountCents,
        DateTime now,
        CancellationToken ct)
    {
        (Payment Payment, Stripe.PaymentIntent Intent)? kept = null;
        var open = booking.Payments
            .Where(p => p.StripePaymentIntentId != null && p.Status is PaymentStatus.Pending or PaymentStatus.Failed)
            .OrderByDescending(p => p.CreatedAt)
            .ToList();
        foreach (var payment in open)
        {
            var intentAccount = payment.StripeAccountId ?? account;
            var intent = await stripeService.GetPaymentIntentAsync(payment.StripePaymentIntentId!, intentAccount, ct);
            if (intent.Status is "succeeded" or "processing" or "requires_capture")
                throw Unavailable();

            if (kept is null
                && intent.Status is not null
                && PayableIntentStatuses.Contains(intent.Status)
                && intent.Amount == amountCents
                && string.Equals(intentAccount, account, StringComparison.Ordinal))
            {
                payment.Status = PaymentStatus.Pending;
                payment.UpdatedAt = now;
                kept = (payment, intent);
                continue;
            }

            if (intent.Status != "canceled")
            {
                await stripeService.CancelPaymentIntentAsync(
                    payment.StripePaymentIntentId!, intentAccount, $"payment-link-replace:{booking.Id:N}:{payment.StripePaymentIntentId}", ct);
            }

            payment.Status = PaymentStatus.Canceled;
            payment.UpdatedAt = now;
        }

        return kept;
    }

    private async Task<bool> QueueEmailAsync(Booking booking, decimal amount, string currency, string url, string? reason)
    {
        var to = booking.Guest?.Email?.Trim();
        if (string.IsNullOrEmpty(to))
        {
            logger.LogWarning("Payment link of booking {BookingId} not e-mailed: the guest has no address", booking.Id);
            return false;
        }

        var branding = await emailBranding.ForOrgOrNullAsync(booking.OrgId, CancellationToken.None);
        var culture = await emailLanguage.CultureOrAsync(booking.OrgId, booking.Id, EmailTemplates.DefaultCulture, cancellationToken: CancellationToken.None);
        var content = EmailTemplates.BookingPaymentLink(
            culture,
            booking.Guest!.FirstName,
            booking.Property.Name,
            booking.CheckInDate,
            booking.CheckOutDate,
            amount,
            currency,
            url,
            branding,
            reason);
        return emailQueue.Enqueue(to, content, EmailTemplates.Names.BookingPaymentLink);
    }

    private static Dictionary<string, string> MetadataOf(Booking booking, bool fromGuestPortal) => new()
    {
        ["bookingId"] = booking.Id.ToString(),
        ["propertyId"] = booking.PropertyId.ToString(),
        ["orgId"] = booking.OrgId.ToString(),
        ["kind"] = CheckoutPaymentKind,
        ["source"] = fromGuestPortal ? "guest-portal" : "host-payment-link",
    };

    private static NotFoundException NotFound() =>
        new("Booking not found") { Code = "booking_not_found", MessageKey = "BookingNotFound" };

    private static DomainRuleException Unavailable() =>
        new(BookingPaymentLinkErrorCodes.Unavailable, BookingPaymentLinkErrorCodes.UnavailableMessageKey);
}
