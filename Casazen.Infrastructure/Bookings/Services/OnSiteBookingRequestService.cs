using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="IOnSiteBookingRequestService"/>
/// <remarks>
/// Each transition runs in a READ COMMITTED transaction that takes the advisory lock of the host cancellation of the same
/// booking (BK-02: an answer and a cancellation never interleave) and then the booking row (<c>FOR UPDATE</c>: the expiry
/// job, which uses <c>SKIP LOCKED</c>, leaves it alone; a job already holding it makes the answer wait and then see the
/// expired request). Acceptance also takes the property's iCal-sync lock before the booking lock, so a feed sync cannot
/// insert an OTA block between the final block check and the confirmation commit. The booking is read again under the
/// locks, so the second of two concurrent answers finds it no longer pending and gets 409. Without PostgreSQL (EF InMemory
/// in unit tests) nothing is locked.
/// </remarks>
public sealed class OnSiteBookingRequestService(
    AppDbContext db,
    PropertyICalSyncService propertyICalSyncService,
    OnSiteRequestNotifier notifier,
    BookingNotifier bookingNotifier,
    IConfiguration configuration,
    ILogger<OnSiteBookingRequestService> logger,
    TimeProvider? timeProvider = null,
    IDomainEventRecorder? domainEvents = null,
    IStripeService? stripeService = null,
    IFeatureFlags? features = null) : IOnSiteBookingRequestService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<OnSiteRequestSnapshot> ConfirmGuestEmailAsync(
        Guid bookingId,
        string token,
        CancellationToken cancellationToken = default)
    {
        Booking booking;
        var forwarded = false;
        await using (var transaction = await BeginLockedAsync(bookingId, cancellationToken))
        {
            booking = await ReadUnderLockAsync(bookingId, cancellationToken) ?? throw LinkInvalid();
            if (booking.Source != BookingSource.Direct ||
                booking.PaymentOption != PaymentOption.OnSite ||
                OnSiteRequests.AwaitingCard(booking) ||
                !OnSiteRequests.EmailVerificationTokenMatches(booking.GuestEmailVerificationTokenHash, token))
            {
                throw LinkInvalid();
            }

            var now = UtcNow();
            if (booking.GuestEmailVerifiedAt is null)
            {
                var expiredByJob = booking.CancellationReason == BookingCancellationReason.OnSiteEmailNotConfirmed;
                if (booking.Status != BookingStatus.Pending && !expiredByJob)
                    throw new DomainConflictException(OnSiteRequestErrorCodes.NotPending, "OnSiteRequestNotPending");
                if (expiredByJob || booking.RequestExpiresAt is not { } confirmBy || confirmBy < now)
                    throw new DomainConflictException(OnSiteRequestErrorCodes.Expired, "OnSiteRequestLinkExpired");

                booking.GuestEmailVerifiedAt = now;
                booking.RequestExpiresAt = now.AddHours(OnSiteRequests.GetApprovalHours(configuration));
                booking.UpdatedAt = now;
                await db.SaveChangesAsync(cancellationToken);
                if (transaction is not null)
                    await transaction.CommitAsync(cancellationToken);
                forwarded = true;
                logger.LogInformation(
                    "On-site request {BookingId}: guest email confirmed, sent to the host until {RequestExpiresAt:o}",
                    booking.Id,
                    booking.RequestExpiresAt);
            }
        }

        if (forwarded)
            await notifier.HostNewRequestAsync(booking.Id, cancellationToken);

        var current = UtcNow();
        var snapshot = new OnSiteRequestSnapshot(
            booking.Id,
            booking.Status,
            OnSiteRequests.StateOf(booking, current),
            booking.Status == BookingStatus.Pending ? booking.RequestExpiresAt : null);
        if (features?.IsEnabled(FeatureFlags.OnSiteRequestInlineLookup) != true || booking.GuestEmailVerifiedAt is null)
            return snapshot;

        var outcome = CheckoutOutcomes.StateOf(booking, CheckoutHolds.CutoffAt(current, CheckoutHolds.GetTtlMinutes(configuration)));
        // The verification link can be revisited after the request closes. It must not reveal the code then.
        var showCode = snapshot.State == OnSiteRequestState.AwaitingHostApproval || booking.Status == BookingStatus.Confirmed;
        return snapshot with
        {
            Outcome = outcome,
            BookingCode = showCode ? BookingCodes.Format(booking.BookingCode) : null,
        };
    }

    public async Task<IReadOnlyList<Booking>> GetAwaitingHostApprovalAsync(
        HostScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var query = db.Bookings
            .AsNoTracking()
            .Where(b => b.OrgId == scope.OrgId)
            .Where(OnSiteRequests.IsAwaitingHostApproval(UtcNow()))
            .InScope(scope);

        return await query
            .Include(b => b.Guest)
            .Include(b => b.Property)
            .OrderBy(b => b.RequestExpiresAt)
            .ThenBy(b => b.CheckInDate)
            .ToListAsync(cancellationToken);
    }

    public async Task<Booking> AcceptAsync(Guid bookingId, CancellationToken cancellationToken = default)
    {
        var propertyId = await db.Bookings
            .AsNoTracking()
            .Where(b => b.Id == bookingId)
            .Select(b => (Guid?)b.PropertyId)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException("Booking not found");

        Booking booking;
        await using (var transaction = await BeginLockedForAcceptanceAsync(propertyId, bookingId, cancellationToken))
        {
            booking = await LoadAwaitingHostAsync(bookingId, cancellationToken);

            if (await propertyICalSyncService.HasOverlappingBlockAsync(
                    booking.PropertyId, booking.CheckInDate, booking.CheckOutDate, cancellationToken))
            {
                throw new DomainConflictException(OnSiteRequestErrorCodes.DatesBlocked, "OnSiteRequestDatesBlocked");
            }

            var now = UtcNow();
            booking.Status = BookingStatus.Confirmed;
            booking.ConfirmedAt = now;
            booking.RequestExpiresAt = null;
            booking.UpdatedAt = now;
            await BookingEvents.RecordAsync(domainEvents, db, DomainEventType.BookingConfirmed, booking, BookingEventOrigin.Host, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);
        }

        logger.LogInformation("On-site request {BookingId} accepted by the host: booking confirmed", booking.Id);
        await bookingNotifier.BookingConfirmedAsync(booking.Id, BookingConfirmationKind.OnSite, cancellationToken);
        return booking;
    }

    public async Task<Booking> DeclineAsync(Guid bookingId, string? messageToGuest, CancellationToken cancellationToken = default)
    {
        Booking booking;
        await using (var transaction = await BeginLockedAsync(bookingId, cancellationToken))
        {
            booking = await LoadAwaitingHostAsync(bookingId, cancellationToken);

            var now = UtcNow();
            booking.Status = BookingStatus.Cancelled;
            booking.CancelledAt = now;
            booking.CancellationReason = BookingCancellationReason.OnSiteRequestDeclined;
            booking.RequestExpiresAt = null;
            booking.UpdatedAt = now;
            foreach (var payment in await db.Payments
                         .Where(p => p.BookingId == booking.Id &&
                                     (p.Status == PaymentStatus.Pending || p.Status == PaymentStatus.Failed))
                         .ToListAsync(cancellationToken))
            {
                payment.Status = PaymentStatus.Canceled;
                payment.UpdatedAt = now;
            }

            await BookingEvents.RecordAsync(domainEvents, db, DomainEventType.BookingCancelled, booking, BookingEventOrigin.System, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);
        }

        if (stripeService != null)
            await OnSiteCardGuarantee.ReleaseAsync(booking, stripeService, logger, cancellationToken);
        logger.LogInformation("On-site request {BookingId} declined by the host: dates released", booking.Id);
        await notifier.DeclinedAsync(booking.Id, string.IsNullOrWhiteSpace(messageToGuest) ? null : messageToGuest.Trim(), cancellationToken);
        return booking;
    }

    /// <summary>The request under the locks, if the host can still answer it; otherwise the reason as a domain error.</summary>
    private async Task<Booking> LoadAwaitingHostAsync(Guid bookingId, CancellationToken cancellationToken)
    {
        var booking = await ReadUnderLockAsync(bookingId, cancellationToken)
            ?? throw new NotFoundException("Booking not found");

        if (booking.Source != BookingSource.Direct || booking.PaymentOption != PaymentOption.OnSite)
            throw new DomainRuleException(OnSiteRequestErrorCodes.NotOnSiteRequest, "BookingNotOnSiteRequest");
        if (booking.Status != BookingStatus.Pending)
            throw new DomainConflictException(OnSiteRequestErrorCodes.NotPending, "OnSiteRequestNotPending");
        if (booking.RequestExpiresAt is not { } expiresAt || expiresAt < UtcNow())
            throw new DomainConflictException(OnSiteRequestErrorCodes.Expired, "OnSiteRequestExpired");
        if (OnSiteRequests.AwaitingCard(booking))
            throw new DomainConflictException("onsite_guarantee_required", "OnSiteGuaranteeRequired");
        if (booking.GuestEmailVerifiedAt is null)
            throw new DomainConflictException(OnSiteRequestErrorCodes.EmailNotConfirmed, "OnSiteRequestEmailNotConfirmed");

        return booking;
    }

    /// <summary>
    /// The booking as committed now. The context may already track it (the controller read it for the authorization,
    /// before the locks): a tracked entity is not refreshed by a query, so it is reloaded, otherwise the second of two
    /// concurrent answers would still see it pending.
    /// </summary>
    private async Task<Booking?> ReadUnderLockAsync(Guid bookingId, CancellationToken cancellationToken)
    {
        var booking = await db.Bookings.SingleOrDefaultAsync(b => b.Id == bookingId, cancellationToken);
        if (booking is not null)
            await db.Entry(booking).ReloadAsync(cancellationToken);
        return booking;
    }

    private async Task<IDbContextTransaction?> BeginLockedAsync(Guid bookingId, CancellationToken cancellationToken)
    {
        var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db,
            cancellationToken,
            (PostgresAdvisoryLocks.Scope.BookingCancellation, bookingId.ToString("N")));
        if (!db.Database.IsNpgsql())
            return transaction;

        try
        {
            await db.Database
                .SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM "Bookings" WHERE "Id" = {bookingId} FOR UPDATE""")
                .ToListAsync(cancellationToken);
        }
        catch
        {
            if (transaction is not null)
                await transaction.DisposeAsync();
            throw;
        }

        return transaction;
    }

    private async Task<IDbContextTransaction?> BeginLockedForAcceptanceAsync(
        Guid propertyId,
        Guid bookingId,
        CancellationToken cancellationToken)
    {
        var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db,
            cancellationToken,
            (PostgresAdvisoryLocks.Scope.PropertyICalSync, propertyId.ToString()),
            (PostgresAdvisoryLocks.Scope.BookingCancellation, bookingId.ToString("N")));
        if (!db.Database.IsNpgsql())
            return transaction;

        try
        {
            await db.Database
                .SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM "Bookings" WHERE "Id" = {bookingId} FOR UPDATE""")
                .ToListAsync(cancellationToken);
        }
        catch
        {
            if (transaction is not null)
                await transaction.DisposeAsync();
            throw;
        }

        return transaction;
    }

    private static NotFoundException LinkInvalid() =>
        new("On-site request confirmation link not valid")
        {
            Code = OnSiteRequestErrorCodes.LinkInvalid,
            MessageKey = "OnSiteRequestLinkInvalid",
        };

    private DateTime UtcNow() => _clock.GetUtcNow().UtcDateTime;
}
