using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Stripe;

namespace Casazen.Infrastructure.Services;

public sealed record DeferredChargeRun(int Succeeded, int Processing, int AwaitingGuest, int Errors, int Cancelled, int Skipped)
{
    public static DeferredChargeRun Empty { get; } = new(0, 0, 0, 0, 0, 0);
}

public enum DeferredChargeWebhookOutcome
{
    Ignored,

    Applied,

    SettleAsCheckoutPayment,
}

public sealed record DeferredChargeWebhookResult(DeferredChargeWebhookOutcome Outcome, DeferredChargeNotice? Notice = null)
{
    public static DeferredChargeWebhookResult Ignored { get; } = new(DeferredChargeWebhookOutcome.Ignored);
}

public enum DeferredChargeNoticeKind
{
    GuestMustPay,

    ChargeNotAttempted,

    Cancelled,
}

public sealed record DeferredChargeNotice(
    Guid BookingId,
    DeferredChargeNoticeKind Kind,
    string? CheckoutToken = null,
    DateOnly? CancellationDay = null);

/// <summary>
/// The deferred payment of the public checkout, "Paga alla scadenza" (task BK-08, audit defect A3-14): off-session charge
/// of the saved payment method on the host's connected account, payment state from the PaymentIntent status and the
/// webhooks, guest and host emails on failure, limited attempts, automatic cancellation. Rules and settings:
/// <see cref="DeferredCharges"/>; context <c>docs/documentazione-tecnica.md#4-booking-engine-e-siti-pubblici</c> and Stripe deferred charges.
/// </summary>
/// <remarks>
/// <para>
/// Each booking is handled in its own READ COMMITTED transaction under the BK-02 booking-cancellation and payment-refund
/// advisory locks, held for the Stripe calls: two runs of the job, the payment webhook and a host cancellation of the
/// same booking take turns, and a run that waited reads the booking again (attempt of the day already made: skipped).
/// The attempt is recorded in the same transaction as its result; a crash before the commit leaves no attempt, and the
/// retry sends the same idempotency key (same PaymentIntent). Before creating a PaymentIntent the customer's
/// PaymentIntents are read on the connected account, so an attempt whose answer was lost never creates a second charge.
/// </para>
/// <para>
/// Emails go through the booking emails of BK-10 (<see cref="BookingNotifier"/>), queued after the commit (FD-13); logs
/// carry booking, payment and Stripe ids only.
/// </para>
/// </remarks>
public sealed class DeferredChargeService(
    AppDbContext db,
    IStripeService stripeService,
    BookingNotifier notifier,
    IConfiguration configuration,
    ILogger<DeferredChargeService> logger,
    TimeProvider? timeProvider = null,
    IDomainEventRecorder? domainEvents = null,
    PaymentRefundService? refundService = null,
    IPaymentRefundRetryScheduler? refundRetryScheduler = null)
{
    private const string PaymentIntentUnexpectedStateCode = "payment_intent_unexpected_state";

    internal const string BookingEditChargeKind = "direct-booking";

    private static readonly HashSet<string> PayableStatuses = new(StringComparer.Ordinal)
    {
        "requires_payment_method",
        "requires_confirmation",
        "requires_action",
    };

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    private enum Step
    {
        Succeeded,
        Processing,
        AwaitingGuest,
        Error,
        Cancelled,
        Skipped,
    }

    private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// One run of the <c>direct-booking-charge</c> job: every confirmed "Paga alla scadenza" booking whose deadline has
    /// come and whose payment was not collected is charged (at most once per Rome day), synchronized with Stripe while in
    /// flight, or cancelled when unpaid past its cancellation day.
    /// </summary>
    public async Task<DeferredChargeRun> RunDueChargesAsync(CancellationToken cancellationToken = default)
    {
        var today = _clock.TodayInRome();
        var maxAttempts = DeferredCharges.GetMaxAttempts(configuration);

        var bookingIds = await db.Bookings
            .AsNoTracking()
            .Where(b => (b.PaymentOption == PaymentOption.OnCancellationDeadline || b.PaymentOption == PaymentOption.Deposit) &&
                        b.FreeRefundDeadline != null &&
                        b.FreeRefundDeadline <= today &&
                        (b.Status == BookingStatus.Confirmed ||
                         b.Status == BookingStatus.CheckedIn ||
                         b.Status == BookingStatus.CheckedOut))
            // Collected (possibly refunded since) or canceled: never charged again.
            .Where(b => !db.Payments.Any(p =>
                p.BookingId == b.Id &&
                (p.Description == DeferredCharges.PaymentDescription ||
                 p.Description == DeferredCharges.LegacyPaymentDescription ||
                 p.TransactionId == b.StripeSetupIntentId) &&
                (p.Status == PaymentStatus.Completed ||
                 p.Status == PaymentStatus.Refunded ||
                 p.Status == PaymentStatus.PartiallyRefunded ||
                 p.Status == PaymentStatus.Canceled)))
            .Where(b => b.DeferredChargeAttempts < maxAttempts ||
                        (b.DeferredChargeFailedAt != null && b.Status == BookingStatus.Confirmed && b.CheckInDate > today) ||
                        db.Payments.Any(p => p.BookingId == b.Id && p.Status == PaymentStatus.Processing))
            .OrderBy(b => b.FreeRefundDeadline)
            .ThenBy(b => b.Id)
            .Select(b => b.Id)
            .ToListAsync(cancellationToken);

        if (bookingIds.Count == 0)
            return DeferredChargeRun.Empty;

        int succeeded = 0, processing = 0, awaitingGuest = 0, errors = 0, cancelled = 0, skipped = 0;
        foreach (var bookingId in bookingIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (step, notice) = await ProcessBookingAsync(bookingId, today, maxAttempts, cancellationToken);
            if (notice is not null)
                await CompleteAsync(notice, cancellationToken);

            switch (step)
            {
                case Step.Succeeded: succeeded++; break;
                case Step.Processing: processing++; break;
                case Step.AwaitingGuest: awaitingGuest++; break;
                case Step.Error: errors++; break;
                case Step.Cancelled: cancelled++; break;
                default: skipped++; break;
            }
        }

        return new DeferredChargeRun(succeeded, processing, awaitingGuest, errors, cancelled, skipped);
    }

    private async Task<(Step Step, DeferredChargeNotice? Notice)> ProcessBookingAsync(
        Guid bookingId,
        DateTime today,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        try
        {
            var paymentIds = await db.Payments
                .Where(p => p.BookingId == bookingId)
                .Select(p => p.Id)
                .ToListAsync(cancellationToken);
            var locks = new List<(PostgresAdvisoryLocks.Scope, string)>
            {
                (PostgresAdvisoryLocks.Scope.BookingCancellation, bookingId.ToString("N")),
            };
            locks.AddRange(paymentIds.Order().Select(id => (PostgresAdvisoryLocks.Scope.PaymentRefund, id.ToString("N"))));

            await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
                db, cancellationToken, locks.ToArray());

            var booking = await db.Bookings
                .Include(b => b.Payments)
                .Include(b => b.Org)
                .SingleOrDefaultAsync(b => b.Id == bookingId, cancellationToken);
            if (booking is null || !IsDue(booking, today))
                return (Step.Skipped, null);

            var payment = DeferredCharges.FindPayment(booking, booking.Payments);
            if (payment is not null && (DeferredCharges.IsCollected(payment.Status) || payment.Status == PaymentStatus.Canceled))
                return (Step.Skipped, null);

            if (payment?.Status != PaymentStatus.Processing && DeferredCharges.AmountDue(booking, booking.Payments) <= 0m)
                return (Step.Skipped, null);

            var account = payment?.StripeAccountId
                          ?? BookingDepositRules.FindPayment(booking.Payments)?.StripeAccountId
                          ?? booking.Org.StripeConnectedAccountId;
            (Step Step, DeferredChargeNotice? Notice) result;
            if (payment?.Status == PaymentStatus.Processing)
                result = await SynchronizeInFlightAsync(booking, payment, account, cancellationToken);
            else if (IsCancellationDue(booking, today))
                result = await CancelUnpaidAsync(booking, payment, account, cancellationToken);
            else if (booking.DeferredChargeAttempts < maxAttempts && booking.DeferredChargeLastAttemptOn != today)
                result = await AttemptAsync(booking, payment, account, today, maxAttempts, cancellationToken);
            else
                return (Step.Skipped, null);

            await db.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Deferred charge of booking {BookingId} could not be processed; the next run retries it", bookingId);
            db.ChangeTracker.Clear();
            return (Step.Error, null);
        }
    }

    private static bool IsDue(Booking booking, DateTime today) =>
        DeferredCharges.ChargesAtDeadline(booking.PaymentOption) &&
        booking.FreeRefundDeadline is { } deadline &&
        deadline <= today &&
        booking.Status is BookingStatus.Confirmed or BookingStatus.CheckedIn or BookingStatus.CheckedOut;

    private bool IsCancellationDue(Booking booking, DateTime today) =>
        booking.Status == BookingStatus.Confirmed &&
        DeferredCharges.CancellationDay(booking, DeferredCharges.GetCancelAfterDays(configuration)) is { } day &&
        RomeCalendar.DateInRome(today) >= day &&
        RomeCalendar.DateInRome(today) < RomeCalendar.DateInRome(booking.CheckInDate);

    internal bool CanAttemptRecovery(Booking booking)
    {
        var today = _clock.TodayInRome();
        return IsDue(booking, today) && !IsCancellationDue(booking, today)
            && booking.DeferredChargeLastAttemptOn != today
            && booking.DeferredChargeAttempts < DeferredCharges.GetMaxAttempts(configuration);
    }

    // The caller holds the booking and payment locks, commits the status and delivers the returned notice after commit.
    internal async Task<DeferredChargeNotice?> AttemptRecoveryAsync(Booking booking, Payment payment, string account, CancellationToken ct)
    {
        var (step, notice) = await AttemptAsync(booking, payment, account, _clock.TodayInRome(),
            DeferredCharges.GetMaxAttempts(configuration), ct);
        if (step == Step.Error)
            throw new Casazen.Core.Exceptions.PaymentProcessingException("Deferred charge was not confirmed");
        return notice;
    }

    /// <summary>One off-session attempt, recorded with its result in the booking's transaction.</summary>
    private async Task<(Step, DeferredChargeNotice?)> AttemptAsync(
        Booking booking,
        Payment? payment,
        string? account,
        DateTime today,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        var attempt = booking.DeferredChargeAttempts + 1;
        booking.DeferredChargeAttempts = attempt;
        booking.DeferredChargeLastAttemptOn = today;
        booking.UpdatedAt = UtcNow;

        PaymentIntent? paymentIntent = null;
        string? failure = null;
        if (string.IsNullOrWhiteSpace(account) ||
            string.IsNullOrWhiteSpace(booking.StripeCustomerId) ||
            string.IsNullOrWhiteSpace(booking.StripePaymentMethodId))
        {
            failure = "no connected account or saved payment method";
        }
        else
        {
            try
            {
                paymentIntent = await ChargeAsync(booking, payment, account, attempt, cancellationToken);
            }
            catch (StripeException ex) when (ex.StripeError?.PaymentIntent is { } failed)
            {
                paymentIntent = failed;
                logger.LogWarning(
                    "Deferred charge of booking {BookingId} failed (attempt {Attempt}): {Code} {DeclineCode}",
                    booking.Id,
                    attempt,
                    ex.StripeError.Code,
                    ex.StripeError.DeclineCode);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failure = ex is StripeException stripeError ? $"Stripe {stripeError.StripeError?.Code ?? stripeError.HttpStatusCode.ToString()}" : ex.GetType().Name;
                logger.LogError(ex, "Deferred charge of booking {BookingId} not attempted on Stripe (attempt {Attempt})", booking.Id, attempt);
            }
        }

        if (paymentIntent is null)
        {
            logger.LogWarning(
                "Deferred charge of booking {BookingId}: attempt {Attempt} of {MaxAttempts} without payment ({Failure})",
                booking.Id,
                attempt,
                maxAttempts,
                failure);
            return attempt >= maxAttempts && booking.DeferredChargeFailedAt is null
                ? (Step.Error, new DeferredChargeNotice(booking.Id, DeferredChargeNoticeKind.ChargeNotAttempted))
                : (Step.Error, null);
        }

        var notice = await ApplyPaymentIntentAsync(booking, payment, paymentIntent, account, cancellationToken);
        logger.LogInformation(
            "Deferred charge of booking {BookingId}: attempt {Attempt}, payment intent {PaymentIntentId} {Status}",
            booking.Id,
            attempt,
            paymentIntent.Id,
            paymentIntent.Status);
        return (StepOf(paymentIntent.Status), notice);
    }

    /// <summary>
    /// The PaymentIntent of this attempt: the booking's own one confirmed again when the previous attempt failed, one of
    /// a lost answer adopted, or a new one (off-session, idempotency key of booking, deadline and attempt).
    /// </summary>
    private async Task<PaymentIntent> ChargeAsync(
        Booking booking,
        Payment? payment,
        string account,
        int attempt,
        CancellationToken cancellationToken)
    {
        var existing = payment is not null && PaymentRefundService.PaymentIntentIdOf(payment) is { } paymentIntentId
            ? await stripeService.GetPaymentIntentAsync(paymentIntentId, account, cancellationToken)
            : await FindLostPaymentIntentAsync(booking, account, cancellationToken);

        if (existing is null)
        {
            return await stripeService.ChargePaymentMethodAsync(
                account,
                booking.StripeCustomerId!,
                booking.StripePaymentMethodId!,
                ToCents(DeferredCharges.AmountDue(booking, booking.Payments)),
                await StripeCurrencyOfAsync(booking, cancellationToken),
                new Dictionary<string, string>
                {
                    ["bookingId"] = booking.Id.ToString(),
                    ["propertyId"] = booking.PropertyId.ToString(),
                    ["orgId"] = booking.OrgId.ToString(),
                    ["kind"] = DeferredCharges.Kind,
                },
                DeferredCharges.CreationIdempotencyKey(booking.Id, booking.FreeRefundDeadline!.Value, attempt),
                cancellationToken);
        }

        if (existing.Status is not null && PayableStatuses.Contains(existing.Status))
        {
            // Includes an intent discovered after an earlier request timed out. The amount must still be the agreed charge.
            if (existing.Amount != ToCents(DeferredCharges.AmountDue(booking, booking.Payments)) || existing.CustomerId != booking.StripeCustomerId
                || existing.Currency != await StripeCurrencyOfAsync(booking, cancellationToken))
                throw new InvalidOperationException("The existing deferred charge no longer matches the booking.");
            return await stripeService.ConfirmPaymentIntentOffSessionAsync(
                existing.Id,
                account,
                booking.StripePaymentMethodId!,
                DeferredCharges.ConfirmationIdempotencyKey(existing.Id, attempt),
                cancellationToken);
        }

        return existing;
    }

    /// <summary>
    /// The difference of a price raised after the booking was made (E08/F02/US01/T01, NF-75): <paramref name="amount"/> is charged, off-session, to the card
    /// the booking saved (<see cref="Booking.StripePaymentMethodId"/> of <see cref="Booking.StripeCustomerId"/>) on the connected account
    /// <paramref name="account"/>, with <paramref name="idempotencyKey"/> so a request repeated after an answer was lost gets the same charge, never a second
    /// one. The PaymentIntent is of the checkout's kind (<c>direct-booking</c>), so the payment webhook settles one that Stripe is still processing like any
    /// payment of a confirmed booking; it is not the deferred charge of the deadline (<see cref="DeferredCharges.Kind"/>), which this never touches.
    /// A card that needs the guest (authentication required, declined) makes Stripe answer 402: the <see cref="StripeException"/> goes up to the caller.
    /// </summary>
    public async Task<PaymentIntent> ChargeSavedCardAsync(
        Booking booking,
        string account,
        decimal amount,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(booking);
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        if (string.IsNullOrWhiteSpace(booking.StripeCustomerId) || string.IsNullOrWhiteSpace(booking.StripePaymentMethodId))
            throw new InvalidOperationException($"Booking {booking.Id} has no saved card to charge.");

        return await stripeService.ChargePaymentMethodAsync(
            account,
            booking.StripeCustomerId,
            booking.StripePaymentMethodId,
            ToCents(amount),
            await StripeCurrencyOfAsync(booking, cancellationToken),
            new Dictionary<string, string>
            {
                ["bookingId"] = booking.Id.ToString(),
                ["propertyId"] = booking.PropertyId.ToString(),
                ["orgId"] = booking.OrgId.ToString(),
                ["kind"] = BookingEditChargeKind,
                ["source"] = "booking-edit",
            },
            idempotencyKey,
            cancellationToken);
    }

    /// <summary>
    /// The currency of the charge, the way Stripe wants it: the one of the property of the booking (CHF-MONEY), the one the stay was priced
    /// in. Read as a single column with the query filters off, not with an <c>Include</c>: the booking is already in the system, and a
    /// property that was soft-deleted since must not make the charge of a stay that is owed disappear from the job.
    /// </summary>
    private async Task<string> StripeCurrencyOfAsync(Booking booking, CancellationToken cancellationToken)
    {
        var currency = await db.Properties
            .IgnoreQueryFilters()
            .Where(p => p.Id == booking.PropertyId)
            .Select(p => p.Currency)
            .FirstOrDefaultAsync(cancellationToken);
        return StayCurrency.ForStripe(currency);
    }

    private async Task<PaymentIntent?> FindLostPaymentIntentAsync(Booking booking, string account, CancellationToken cancellationToken)
    {
        var bookingId = booking.Id.ToString();
        var intents = await stripeService.ListCustomerPaymentIntentsAsync(booking.StripeCustomerId!, account, cancellationToken);
        var lost = intents.FirstOrDefault(pi =>
            pi.Status != "canceled" &&
            pi.Metadata is not null &&
            pi.Metadata.TryGetValue("kind", out var kind) && kind == DeferredCharges.Kind &&
            pi.Metadata.TryGetValue("bookingId", out var id) && id == bookingId);
        if (lost is not null)
        {
            logger.LogWarning(
                "Deferred charge of booking {BookingId}: payment intent {PaymentIntentId} of an earlier attempt found on Stripe ({Status})",
                booking.Id,
                lost.Id,
                lost.Status);
        }

        return lost;
    }

    private async Task<(Step, DeferredChargeNotice?)> SynchronizeInFlightAsync(
        Booking booking,
        Payment payment,
        string? account,
        CancellationToken cancellationToken)
    {
        if (PaymentRefundService.PaymentIntentIdOf(payment) is not { } paymentIntentId || string.IsNullOrWhiteSpace(account))
            return (Step.Skipped, null);

        var paymentIntent = await stripeService.GetPaymentIntentAsync(paymentIntentId, account, cancellationToken);
        if (DeferredCharges.StatusOf(paymentIntent.Status) == PaymentStatus.Processing)
            return (Step.Skipped, null);

        var notice = await ApplyPaymentIntentAsync(booking, payment, paymentIntent, account, cancellationToken);
        return (StepOf(paymentIntent.Status), notice);
    }

    private async Task<(Step, DeferredChargeNotice?)> CancelUnpaidAsync(
        Booking booking,
        Payment? payment,
        string? account,
        CancellationToken cancellationToken)
    {
        if (payment is not null && PaymentRefundService.PaymentIntentIdOf(payment) is { } paymentIntentId && !string.IsNullOrWhiteSpace(account))
        {
            var current = await stripeService.GetPaymentIntentAsync(paymentIntentId, account, cancellationToken);
            if (current.Status != "canceled")
            {
                if (current.Status is null || !PayableStatuses.Contains(current.Status))
                    return (StepOf(current.Status), await ApplyPaymentIntentAsync(booking, payment, current, account, cancellationToken));

                try
                {
                    current = await stripeService.CancelPaymentIntentAsync(
                        paymentIntentId, account, $"deferred-charge-cancel:{booking.Id:N}:{paymentIntentId}", cancellationToken);
                }
                catch (StripeException ex) when (ex.StripeError?.Code == PaymentIntentUnexpectedStateCode)
                {
                    current = await stripeService.GetPaymentIntentAsync(paymentIntentId, account, cancellationToken);
                }

                if (current.Status != "canceled")
                    return (StepOf(current.Status), await ApplyPaymentIntentAsync(booking, payment, current, account, cancellationToken));
            }
        }

        if (!string.IsNullOrWhiteSpace(booking.StripePaymentMethodId) && !string.IsNullOrWhiteSpace(account))
        {
            try
            {
                await stripeService.DetachPaymentMethodAsync(booking.StripePaymentMethodId, account, cancellationToken);
            }
            catch (StripeException ex)
            {
                logger.LogWarning(ex, "Saved payment method of booking {BookingId} could not be detached", booking.Id);
            }
        }

        var now = UtcNow;
        if (payment is not null)
        {
            payment.Status = PaymentStatus.Canceled;
            payment.UpdatedAt = now;
        }

        booking.Status = BookingStatus.Cancelled;
        booking.CancelledAt = now;
        booking.CancellationReason = BookingCancellationReason.DeferredPaymentNotCompleted;
        booking.UpdatedAt = now;
        await RefundDepositByPolicyAsync(booking, cancellationToken);

        await BookingEvents.RecordAsync(domainEvents, db, DomainEventType.BookingCancelled, booking, BookingEventOrigin.System, cancellationToken);
        logger.LogInformation(
            "Booking {BookingId} cancelled: deferred payment not completed since {FailedAt}; dates released",
            booking.Id,
            booking.DeferredChargeFailedAt);
        return (Step.Cancelled, new DeferredChargeNotice(booking.Id, DeferredChargeNoticeKind.Cancelled));
    }

    /// <summary>
    /// A stay cancelled because its balance was not paid treats the deposit as a cancellation by the guest on the same day: back what the
    /// policy gives, the rest stays with the host. The job of the refunds sends it to Stripe after the commit.
    /// </summary>
    private async Task RefundDepositByPolicyAsync(Booking booking, CancellationToken cancellationToken)
    {
        if (booking.PaymentOption != PaymentOption.Deposit
            || BookingDepositRules.FindPayment(booking.Payments) is not { Status: PaymentStatus.Completed or PaymentStatus.PartiallyRefunded } deposit)
            return;
        if (refundService is null || refundRetryScheduler is null)
            throw new InvalidOperationException("The refund of the deposit is not available.");

        await db.Entry(booking).Reference(b => b.Property).Query().IgnoreQueryFilters().Include(p => p.CancellationPolicy).LoadAsync(cancellationToken);
        var refunds = await db.PaymentRefunds.Where(r => r.PaymentId == deposit.Id).ToListAsync(cancellationToken);
        var refundable = PaymentRefundService.Summarize(deposit, refunds).RefundableAmount;
        var amount = CancellationRefundPolicy.EvaluateGuestRefund(booking, _clock.GetUtcNow(), refundable).Amount;
        if (amount <= 0m)
            return;

        var refund = await refundService.ReserveAsync(
            deposit, amount, PaymentRefundOrigin.BookingCancellation, reason: null, requestedByUserId: null, cancellationToken);
        refundRetryScheduler.ScheduleSubmit(refund.Id);
    }

    /// <summary>
    /// Applies an event of a deferred charge PaymentIntent (<c>metadata.kind = direct-booking-deadline-charge</c>) from the
    /// Connect endpoint or the platform endpoint (with the event's <c>account</c>), inside the event transaction (PL-10).
    /// Call <see cref="CompleteAsync"/> with the result's notice once the event is committed.
    /// </summary>
    public async Task<DeferredChargeWebhookResult> ApplyPaymentIntentEventAsync(
        PaymentIntent paymentIntent,
        string eventType,
        WebhookSource source,
        string? eventAccountId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paymentIntent);
        if (source == WebhookSource.Platform && string.IsNullOrWhiteSpace(eventAccountId))
        {
            logger.LogWarning(
                "Deferred charge event {EventType} for {PaymentIntentId} from the platform account: ignored", eventType, paymentIntent.Id);
            return DeferredChargeWebhookResult.Ignored;
        }

        var bookingId = await ResolveBookingIdAsync(paymentIntent, cancellationToken);
        if (bookingId is null)
        {
            logger.LogWarning("No booking for deferred charge payment intent {PaymentIntentId}: ignored", paymentIntent.Id);
            return DeferredChargeWebhookResult.Ignored;
        }

        var paymentIds = await db.Payments.Where(p => p.BookingId == bookingId).Select(p => p.Id).ToListAsync(cancellationToken);
        var locks = new List<(PostgresAdvisoryLocks.Scope, string)>
        {
            (PostgresAdvisoryLocks.Scope.BookingCancellation, bookingId.Value.ToString("N")),
        };
        locks.AddRange(paymentIds.Order().Select(id => (PostgresAdvisoryLocks.Scope.PaymentRefund, id.ToString("N"))));
        var ownTransaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, cancellationToken, locks.ToArray());
        if (ownTransaction is not null)
        {
            await ownTransaction.DisposeAsync();
            throw new InvalidOperationException("Deferred charge events must be applied inside the webhook event transaction.");
        }

        var booking = await db.Bookings
            .Include(b => b.Payments)
            .SingleAsync(b => b.Id == bookingId, cancellationToken);
        await db.Entry(booking).ReloadAsync(cancellationToken);
        foreach (var row in booking.Payments)
            await db.Entry(row).ReloadAsync(cancellationToken);

        var payment = booking.Payments.FirstOrDefault(p => PaymentRefundService.PaymentIntentIdOf(p) == paymentIntent.Id)
                      ?? DeferredCharges.FindPayment(booking, booking.Payments);
        if (payment?.StripeAccountId is { } expected &&
            !string.IsNullOrWhiteSpace(eventAccountId) &&
            !string.Equals(expected, eventAccountId, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "Deferred charge payment intent {PaymentIntentId} reported by account {EventAccount}, expected {ExpectedAccount}: ignored",
                paymentIntent.Id,
                eventAccountId,
                expected);
            return DeferredChargeWebhookResult.Ignored;
        }

        var confirmed = booking.Status is BookingStatus.Confirmed or BookingStatus.CheckedIn or BookingStatus.CheckedOut;
        var status = eventType switch
        {
            "payment_intent.succeeded" => PaymentStatus.Completed,
            "payment_intent.processing" => PaymentStatus.Processing,
            "payment_intent.canceled" => PaymentStatus.Canceled,
            _ => PaymentStatus.Failed,
        };

        if (status == PaymentStatus.Completed && !confirmed)
        {
            payment = EnsurePaymentRow(booking, payment, paymentIntent, eventAccountId);
            payment.TransactionId = paymentIntent.Id;
            payment.StripePaymentIntentId = paymentIntent.Id;
            if (!string.IsNullOrWhiteSpace(eventAccountId))
                payment.StripeAccountId ??= eventAccountId;
            payment.UpdatedAt = UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            logger.LogWarning(
                "Deferred charge {PaymentIntentId} succeeded on booking {BookingId} in status {Status}: settled as a late payment",
                paymentIntent.Id,
                booking.Id,
                booking.Status);
            return new DeferredChargeWebhookResult(DeferredChargeWebhookOutcome.SettleAsCheckoutPayment);
        }

        if (payment is not null && DeferredCharges.IsCollected(payment.Status))
        {
            if (status == PaymentStatus.Completed &&
                !string.Equals(PaymentRefundService.PaymentIntentIdOf(payment), paymentIntent.Id, StringComparison.Ordinal))
            {
                logger.LogError(
                    "Booking {BookingId} has a second succeeded deferred charge {PaymentIntentId} besides payment {PaymentId}: refund one of them",
                    booking.Id,
                    paymentIntent.Id,
                    payment.Id);
                ApplyStatus(booking, EnsurePaymentRow(booking, null, paymentIntent, eventAccountId), paymentIntent, eventAccountId, PaymentStatus.Completed);
                await db.SaveChangesAsync(cancellationToken);
                return new DeferredChargeWebhookResult(DeferredChargeWebhookOutcome.Applied);
            }

            return DeferredChargeWebhookResult.Ignored;
        }

        if (payment?.Status == PaymentStatus.Canceled && status != PaymentStatus.Completed)
            return DeferredChargeWebhookResult.Ignored;

        payment = EnsurePaymentRow(booking, payment, paymentIntent, eventAccountId);
        if (status == PaymentStatus.Completed)
            await GuestPortal.GuestHostExtraService.RecordBookingPaymentAsync(db, booking, cancellationToken);
        var notice = ApplyStatus(booking, payment, paymentIntent, eventAccountId, status);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation(
            "Deferred charge {PaymentIntentId} of booking {BookingId}: {EventType} applied (payment {Status})",
            paymentIntent.Id,
            booking.Id,
            eventType,
            payment.Status);
        return new DeferredChargeWebhookResult(DeferredChargeWebhookOutcome.Applied, notice);
    }

    private async Task<Guid?> ResolveBookingIdAsync(PaymentIntent paymentIntent, CancellationToken cancellationToken)
    {
        var byPayment = await db.Payments
            .Where(p => p.TransactionId == paymentIntent.Id || p.StripePaymentIntentId == paymentIntent.Id)
            .Select(p => (Guid?)p.BookingId)
            .FirstOrDefaultAsync(cancellationToken);
        if (byPayment is not null)
            return byPayment;

        if (paymentIntent.Metadata is not null &&
            paymentIntent.Metadata.TryGetValue("bookingId", out var raw) &&
            Guid.TryParse(raw, out var bookingId) &&
            await db.Bookings.AnyAsync(b => b.Id == bookingId, cancellationToken))
            return bookingId;

        return null;
    }

    private async Task<DeferredChargeNotice?> ApplyPaymentIntentAsync(Booking booking, Payment? payment, PaymentIntent paymentIntent, string? account, CancellationToken cancellationToken)
    {
        payment = EnsurePaymentRow(booking, payment, paymentIntent, account);
        var status = DeferredCharges.StatusOf(paymentIntent.Status);
        if (status == PaymentStatus.Completed)
            await GuestPortal.GuestHostExtraService.RecordBookingPaymentAsync(db, booking, cancellationToken);
        return ApplyStatus(booking, payment, paymentIntent, account, status);
    }

    private DeferredChargeNotice? ApplyStatus(
        Booking booking,
        Payment payment,
        PaymentIntent paymentIntent,
        string? account,
        PaymentStatus status)
    {
        var now = UtcNow;
        payment.TransactionId = paymentIntent.Id;
        payment.StripePaymentIntentId = paymentIntent.Id;
        if (!string.IsNullOrWhiteSpace(account))
            payment.StripeAccountId ??= account;
        payment.UpdatedAt = now;

        switch (status)
        {
            case PaymentStatus.Completed:
                {
                    var completedNow = payment.Status != PaymentStatus.Completed;
                    payment.Status = PaymentStatus.Completed;
                    payment.Amount = paymentIntent.Amount > 0 ? paymentIntent.Amount / 100m : payment.Amount;
                    payment.ProcessedAt ??= now;
                    booking.DeferredChargeFailedAt = null;
                    booking.UpdatedAt = now;

                    if (completedNow)
                        PaymentEvents.RecordSucceeded(domainEvents, db, payment, paymentIntent.Currency);
                    return null;
                }

            case PaymentStatus.Processing:
                payment.Status = PaymentStatus.Processing;
                return null;

            case PaymentStatus.Canceled:
                payment.Status = PaymentStatus.Canceled;
                if (booking.Status != BookingStatus.Cancelled)
                {
                    logger.LogWarning(
                        "Deferred charge {PaymentIntentId} of booking {BookingId} was canceled on Stripe: no further attempt",
                        paymentIntent.Id,
                        booking.Id);
                }

                return null;

            default:
                payment.Status = PaymentStatus.Failed;
                if (booking.DeferredChargeFailedAt is not null ||
                    booking.Status is not (BookingStatus.Confirmed or BookingStatus.CheckedIn or BookingStatus.CheckedOut))
                    return null;

                var token = CheckoutOutcomes.NewToken();
                booking.DeferredChargeFailedAt = now;
                booking.CheckoutTokenHash = CheckoutOutcomes.HashToken(token);
                booking.UpdatedAt = now;
                PaymentEvents.RecordFailed(domainEvents, payment, paymentIntent.Currency);
                return new DeferredChargeNotice(
                    booking.Id,
                    DeferredChargeNoticeKind.GuestMustPay,
                    token,
                    DeferredCharges.CancellationDay(booking, DeferredCharges.GetCancelAfterDays(configuration)));
        }
    }

    private Payment EnsurePaymentRow(Booking booking, Payment? payment, PaymentIntent paymentIntent, string? account)
    {
        if (payment is not null)
            return payment;

        var now = UtcNow;
        payment = new Payment
        {
            BookingId = booking.Id,
            OrgId = booking.OrgId,
            Amount = paymentIntent.Amount > 0 ? paymentIntent.Amount / 100m : DeferredCharges.AmountDue(booking, booking.Payments),
            Status = PaymentStatus.Pending,
            Method = Core.Entities.PaymentMethod.CreditCard,
            TransactionId = paymentIntent.Id,
            StripePaymentIntentId = paymentIntent.Id,
            StripeAccountId = string.IsNullOrWhiteSpace(account) ? null : account,
            Description = DeferredCharges.PaymentDescription,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Payments.Add(payment);
        booking.Payments.Add(payment);
        return payment;
    }

    private static Step StepOf(string? paymentIntentStatus) => DeferredCharges.StatusOf(paymentIntentStatus) switch
    {
        PaymentStatus.Completed => Step.Succeeded,
        PaymentStatus.Processing => Step.Processing,
        PaymentStatus.Canceled => Step.Skipped,
        _ => Step.AwaitingGuest,
    };

    private static long ToCents(decimal amount) => (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);

    public Task CompleteAsync(DeferredChargeNotice notice, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notice);
        return notice.Kind switch
        {
            DeferredChargeNoticeKind.GuestMustPay =>
                notifier.DeferredChargeFailedAsync(notice.BookingId, notice.CheckoutToken!, notice.CancellationDay, cancellationToken),
            DeferredChargeNoticeKind.ChargeNotAttempted => notifier.DeferredChargeNotAttemptedAsync(notice.BookingId, cancellationToken),
            _ => notifier.DeferredChargeCancelledAsync(notice.BookingId, cancellationToken),
        };
    }
}
