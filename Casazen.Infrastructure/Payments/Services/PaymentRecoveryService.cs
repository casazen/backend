using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public sealed record RecoveryCard(string Brand, string Last4, string Reference);
public sealed record PaymentRecoveryOptions(string Currency, string? Reminder, string? Recipient,
    RecoveryCard? Card, bool CardCheckFailed, DateTime? LastReminderQueuedAt);
public sealed record PaymentRecoveryRequest(decimal Amount, string Currency, DateTime? LastReminderQueuedAt, Guid RequestId, string? CardReference = null, string? Recipient = null);
public sealed record PaymentRecoveryResult(string Outcome);

public sealed class PaymentRecoveryService(AppDbContext db, IStripeService stripe, DeferredChargeService deferred,
    PaymentReminderTokens tokens, PublicSiteLinks links, IEmailQueue emails, IConfiguration configuration,
    ILogger<PaymentRecoveryService> logger, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public Task<Guid?> BookingIdAsync(Guid id, CancellationToken ct) =>
        db.Payments.Where(payment => payment.Id == id && payment.OrgId == payment.Booking.OrgId).Select(payment => (Guid?)payment.BookingId).SingleOrDefaultAsync(ct);

    private Task<Booking> LoadAsync(Guid bookingId, bool tracked, CancellationToken ct)
    {
        var bookings = db.Bookings.Include(row => row.Org).Include(row => row.Property).Include(row => row.Guest).Include(row => row.Payments);
        return (tracked ? bookings.AsTracking() : bookings.AsNoTracking()).SingleAsync(booking => booking.Id == bookingId, ct);
    }

    public async Task<PaymentRecoveryOptions> OptionsAsync(Guid bookingId, Guid paymentId, CancellationToken ct)
    {
        var booking = await LoadAsync(bookingId, false, ct);
        var payment = booking.Payments.Single(row => row.Id == paymentId);
        var reminder = ReminderKind(booking, payment);
        RecoveryCard? card = null;
        bool checkFailed = false;
        if (EligibleForCard(booking, payment))
        {
            try
            {
                card = await GetCardAsync(booking, payment, ct);
            }
            catch (Stripe.StripeException ex)
            {
                logger.LogWarning("Card check for payment {PaymentId} failed ({Code})", payment.Id, ex.StripeError?.Code);
                checkFailed = ex.StripeError?.Code != "resource_missing";
            }
        }
        return new(StayCurrency.ForProperty(booking.Property), reminder, booking.Guest?.Email?.Trim(), card, checkFailed,
            payment.LastReminderQueuedAt);
    }

    private static bool IsOpen(Booking booking, Payment payment) =>
        booking.Source is BookingSource.Manual or BookingSource.Direct && booking.Status != BookingStatus.Cancelled
        && payment.Status is PaymentStatus.Pending or PaymentStatus.Failed
        && payment.Amount > 0 && payment.Amount <= HostPaymentLinks.BalanceOf(booking, booking.Payments)
        && !booking.Payments.Any(row => row.Status == PaymentStatus.Processing);

    private bool IsCheckoutPayment(Booking booking, Payment payment)
    {
        if (string.IsNullOrWhiteSpace(booking.CheckoutTokenHash) || payment.StripeIntentOnPlatform
            || !booking.Org.CanTakeDirectPayments || string.IsNullOrWhiteSpace(payment.StripePaymentIntentId))
            return false;
        if (HostPaymentLinks.IsHostPaymentLink(booking) || OnSiteCardGuarantee.IsGuaranteed(booking))
            return HostPaymentLinks.OpenLinkPayment(booking.Payments)?.Id == payment.Id && payment.Amount == HostPaymentLinks.BalanceOf(booking, booking.Payments);
        if (DeferredCharges.AwaitsGuestPayment(booking))
            return DeferredCharges.FindPayment(booking, booking.Payments)?.Id == payment.Id;

        return booking.Source == BookingSource.Direct && booking.Status == BookingStatus.Pending && booking.PaymentOption == PaymentOption.Immediate
            && CheckoutOutcomes.StateOf(booking, CheckoutHolds.CutoffAt(_clock.GetUtcNow().UtcDateTime, CheckoutHolds.GetTtlMinutes(configuration)))
                is CheckoutOutcomeState.AwaitingPayment or CheckoutOutcomeState.PaymentFailed
            && booking.Payments.Where(x => x.StripePaymentIntentId != null).OrderByDescending(x => x.CreatedAt).FirstOrDefault()?.Id == payment.Id;
    }

    private string? ReminderKind(Booking booking, Payment payment)
    {
        if (!IsOpen(booking, payment)) return null;
        if (IsCheckoutPayment(booking, payment) && links.IsConfigured && !string.IsNullOrWhiteSpace(booking.Org.Slug)) return "link";
        if (booking.Status is BookingStatus.Confirmed or BookingStatus.CheckedIn or BookingStatus.CheckedOut
            && payment.Method is PaymentMethod.BankTransfer or PaymentMethod.CashOnArrival
            && PaymentRefundService.PaymentIntentIdOf(payment) == null)
            return "offline";
        return null;
    }

    private bool EligibleForCard(Booking booking, Payment payment)
    {
        if (!IsOpen(booking, payment) || !booking.Org.CanTakeDirectPayments || payment.StripeIntentOnPlatform
            || string.IsNullOrWhiteSpace(booking.StripeSetupIntentId) || string.IsNullOrWhiteSpace(booking.StripePaymentMethodId)
            || string.IsNullOrWhiteSpace(booking.StripeCustomerId)
            || booking.Status is not (BookingStatus.Confirmed or BookingStatus.CheckedIn or BookingStatus.CheckedOut))
            return false;
        if (OnSiteCardGuarantee.IsGuaranteed(booking))
        {
            if (payment.StripeAccountId != booking.Org.StripeConnectedAccountId
                || payment.Amount != HostPaymentLinks.BalanceOf(booking, booking.Payments))
                return false;
            var open = HostPaymentLinks.OpenLinkPayment(booking.Payments);
            return open != null ? open.Id == payment.Id
                : payment.Method == PaymentMethod.CashOnArrival && string.IsNullOrEmpty(payment.TransactionId);
        }
        if (payment.Method != PaymentMethod.CreditCard) return false;
        if (DeferredCharges.IsDeferredPayment(booking, payment))
            return deferred.CanAttemptRecovery(booking) && DeferredCharges.FindPayment(booking, booking.Payments)?.Id == payment.Id
                && payment.Amount == booking.TotalPrice && payment.Amount == HostPaymentLinks.BalanceOf(booking, booking.Payments);
        // An outstanding deadline charge already owns the balance.
        if (booking.PaymentOption == PaymentOption.OnCancellationDeadline
            && DeferredCharges.FindPayment(booking, booking.Payments)?.Status is not (PaymentStatus.Completed or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded))
            return false;
        return IsCheckoutPayment(booking, payment);
    }

    private async Task<RecoveryCard?> GetCardAsync(Booking booking, Payment payment, CancellationToken ct)
    {
        var setup = await stripe.GetSetupIntentAsync(booking.StripeSetupIntentId!, Account(booking, payment), ct);
        if (booking.PaymentOption == PaymentOption.OnSite && !OnSiteCardGuarantee.Covers(setup, booking, payment.Amount))
            return null;
        var method = setup.PaymentMethod;
        if (setup.Status != "succeeded" || setup.Usage != "off_session" || setup.CustomerId != booking.StripeCustomerId
            || method?.Id != booking.StripePaymentMethodId || method?.Type != "card" || method.CustomerId != booking.StripeCustomerId
            || method.Card == null || setup.Metadata?.GetValueOrDefault("bookingId") != booking.Id.ToString())
            return null;
        return new(method.Card.Brand, method.Card.Last4, CheckoutOutcomes.HashToken(method.Id));
    }

    private static string Account(Booking booking, Payment payment) => payment.StripeAccountId ?? booking.Org.StripeConnectedAccountId!;
    private static DomainConflictException Changed() => new("payment_recovery_changed", "PaymentRecoveryChanged");

    private async Task<Stripe.PaymentIntent> ReadIntentAsync(Booking booking, Payment payment, CancellationToken ct)
    {
        var intent = await stripe.GetPaymentIntentAsync(payment.StripePaymentIntentId!, Account(booking, payment), ct);
        if (intent.Amount != payment.Amount * 100m || intent.Currency != StayCurrency.ForStripe(booking.Property.Currency)
            || intent.Metadata?.GetValueOrDefault("bookingId") != booking.Id.ToString())
            throw Changed();
        return intent;
    }

    public async Task<PaymentRecoveryResult> ExecuteAsync(Guid bookingId, Guid id, bool charge, PaymentRecoveryRequest request, CancellationToken ct)
    {
        if (charge && await db.Payments.AsNoTracking().AnyAsync(p => p.BookingId == bookingId && p.Id == id
            && p.Booking.PaymentOption == PaymentOption.OnSite && p.StripePaymentIntentId == null, ct))
            await PrepareOnSiteIntentAsync(bookingId, id, request, ct);

        await using var tx = await LockAsync(bookingId, id, ct);
        var booking = await LoadAsync(bookingId, true, ct);
        var payment = booking.Payments.Single(x => x.Id == id);
        if (!IsOpen(booking, payment) || request.Amount != payment.Amount || request.Currency != StayCurrency.ForProperty(booking.Property)
            || request.RequestId == Guid.Empty)
            throw Changed();

        var outcome = "queued";
        DeferredChargeNotice? notice = null;
        if (charge)
            (outcome, notice) = await ChargeAsync(booking, payment, request, ct);
        else if (!await QueueReminderAsync(booking, payment, request, ct))
            return new("queued");

        payment.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);
        if (notice != null) await deferred.CompleteAsync(notice, ct);
        logger.LogInformation("Payment recovery for {PaymentId}: {Outcome}", id, outcome);
        return new(outcome);
    }

    private Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> LockAsync(Guid bookingId, Guid id, CancellationToken ct) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.BookingCancellation, bookingId.ToString("N")),
            (PostgresAdvisoryLocks.Scope.BookingPayment, bookingId.ToString("N")),
            (PostgresAdvisoryLocks.Scope.PaymentRefund, id.ToString("N")));

    private async Task PrepareOnSiteIntentAsync(Guid bookingId, Guid id, PaymentRecoveryRequest request, CancellationToken ct)
    {
        await using var tx = await LockAsync(bookingId, id, ct);
        var booking = await LoadAsync(bookingId, false, ct);
        var payment = booking.Payments.Single(p => p.Id == id);
        if (payment.StripePaymentIntentId != null) return;
        if (!OnSiteCardGuarantee.IsGuaranteed(booking) || !EligibleForCard(booking, payment)
            || request.RequestId == Guid.Empty || request.Amount != payment.Amount
            || request.Currency != StayCurrency.ForProperty(booking.Property)
            || await GetCardAsync(booking, payment, ct) is not { } card || card.Reference != request.CardReference)
            throw Changed();

        // Persist the unconfirmed intent first. A timeout during confirmation must leave the webhook and a retry the same payment.
        var intent = await stripe.CreateConnectedAccountPaymentIntentAsync(Account(booking, payment),
            decimal.ToInt64(payment.Amount * 100m), StayCurrency.ForStripe(booking.Property.Currency),
            new Dictionary<string, string>
            {
                ["kind"] = "direct-booking",
                ["bookingId"] = booking.Id.ToString(),
                ["orgId"] = booking.OrgId.ToString(),
                ["propertyId"] = booking.PropertyId.ToString(),
            }, $"onsite-balance:{id:N}", OnSiteCardGuarantee.Description, ct);
        var row = await db.Payments.SingleAsync(p => p.BookingId == bookingId && p.Id == id, ct);
        row.StripePaymentIntentId = intent.Id;
        row.TransactionId = intent.Id;
        row.Method = PaymentMethod.CreditCard;
        row.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);
        db.Entry(row).State = EntityState.Detached;
    }

    private async Task<(string Outcome, DeferredChargeNotice? Notice)> ChargeAsync(
        Booking booking, Payment payment, PaymentRecoveryRequest request, CancellationToken ct)
    {
        if (!EligibleForCard(booking, payment) || await GetCardAsync(booking, payment, ct) is not { } card
            || card.Reference != request.CardReference) throw Changed();
        var intent = payment.StripePaymentIntentId == null ? null : await ReadIntentAsync(booking, payment, ct);
        if (intent?.CustomerId != null && intent.CustomerId != booking.StripeCustomerId) throw Changed();
        if (intent?.Status == "requires_action")
            return ("guestRequired", null);

        if (DeferredCharges.IsDeferredPayment(booking, payment))
        {
            var notice = await deferred.AttemptRecoveryAsync(booking, payment, Account(booking, payment), ct);
            var outcome = payment.Status switch
            {
                PaymentStatus.Completed => "collected",
                PaymentStatus.Processing => "processing",
                PaymentStatus.Canceled => "canceled",
                _ => "guestRequired",
            };
            return (outcome, notice);
        }

        if (intent == null) throw Changed();
        if (intent.Status is "succeeded" or "processing" or "requires_capture" or "canceled")
            return (RecordIntentStatus(payment, intent), null);
        if (intent.Status is not ("requires_payment_method" or "requires_confirmation")) throw Changed();
        var account = Account(booking, payment);
        if (intent.CustomerId == null)
            await stripe.SetIntentCustomerAsync(intent.Id, account, booking.StripeCustomerId!, ct);
        try
        {
            intent = await stripe.ConfirmPaymentIntentOffSessionAsync(intent.Id, account, booking.StripePaymentMethodId!,
                $"recovery:{payment.Id:N}:{request.RequestId:N}", ct);
        }
        catch (Stripe.StripeException ex) when (ex.StripeError?.PaymentIntent is { } failed && failed.Id == intent.Id)
        {
            intent = ex.StripeError.PaymentIntent;
        }
        return (RecordIntentStatus(payment, intent), null);
    }

    private static string RecordIntentStatus(Payment payment, Stripe.PaymentIntent intent)
    {
        // The checkout webhook records completion and emits the existing payment event.
        payment.Status = DeferredCharges.StatusOf(intent.Status) switch
        {
            PaymentStatus.Completed or PaymentStatus.Processing => PaymentStatus.Processing,
            var other => other,
        };
        return payment.Status switch
        {
            PaymentStatus.Processing => "processing",
            PaymentStatus.Failed => "guestRequired",
            _ => "canceled",
        };
    }

    private async Task<bool> QueueReminderAsync(Booking booking, Payment payment, PaymentRecoveryRequest request, CancellationToken ct)
    {
        var kind = ReminderKind(booking, payment);
        if (kind == null || string.IsNullOrWhiteSpace(booking.Guest?.Email)
            || !string.Equals(booking.Guest.Email.Trim(), request.Recipient, StringComparison.OrdinalIgnoreCase))
            throw Changed();
        // The version the host saw is single-use, even across simultaneous requests from separate tabs.
        if (payment.LastReminderQueuedAt != request.LastReminderQueuedAt)
        {
            if (payment.LastReminderQueuedAt == null || request.LastReminderQueuedAt > payment.LastReminderQueuedAt) throw Changed();
            return false;
        }
        string? url = null;
        if (kind == "link")
        {
            var intent = await ReadIntentAsync(booking, payment, ct);
            if (intent.Status is not ("requires_payment_method" or "requires_confirmation" or "requires_action")) throw Changed();
            url = links.CheckoutOutcome(booking.Org.Slug!, booking.Id, tokens.Create(booking));
        }
        var content = EmailTemplates.PaymentReminder(booking.Guest.FirstName, booking.Property.Name, payment.Amount, request.Currency, url)
            with
        { DeliveryKey = $"payment-reminder/{payment.Id:N}/{payment.LastReminderQueuedAt?.Ticks ?? 0}" };
        if (!emails.Enqueue(booking.Guest.Email, content, "booking-payment-reminder"))
            throw new DomainRuleException("payment_reminder_not_queued", "PaymentReminderNotQueued");
        payment.LastReminderQueuedAt = _clock.GetUtcNow().UtcDateTime;
        return true;
    }
}
