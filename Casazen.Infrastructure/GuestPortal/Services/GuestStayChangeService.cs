using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.GuestPortal.Events;
using Casazen.Core.Routines.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Casazen.Infrastructure.GuestPortal.Services;

public sealed class GuestStayChangeService(
    AppDbContext db,
    IHostBookingService bookings,
    GuestPortalHostNotifications notifications,
    IDomainEventRecorder domainEvents,
    TimeProvider clock) : IGuestStayChangeService
{
    private const string PendingIndex = "UIX_GuestStayChanges_Pending";
    private const int OldestChild = 17;

    public bool IsOpen(Booking booking) => StayChangeRules.IsOpen(booking, clock.TodayInRome());

    public Task<GuestStayChange?> LatestAsync(Guid orgId, Guid bookingId, CancellationToken ct) =>
        Changes(orgId, bookingId).OrderByDescending(change => change.CreatedAt).FirstOrDefaultAsync(ct);

    public async Task<BookingEditQuote> QuoteAsync(Booking booking, StayWish wish, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(booking);
        ArgumentNullException.ThrowIfNull(wish);

        var (adults, children) = BookingGuestCounts.Of(booking);
        if (!IsOpen(booking) || wish.ChildrenAges.Any(age => age is < 0 or > OldestChild)
            || wish.Arrival < clock.TodayInRomeAsDateOnly() || wish.Departure == default
            || (wish.Arrival == DateOnly.FromDateTime(booking.CheckInDate)
                && wish.Departure == DateOnly.FromDateTime(booking.CheckOutDate)
                && wish.Adults == adults && wish.ChildrenAges.Count == children))
        {
            throw new DomainRuleException("guest_stay_change_invalid", "GuestStayChangeInvalid");
        }

        return await bookings.QuoteEditAsync(new HostBookingUpdate(booking.Id, Midnight(wish.Arrival), Midnight(wish.Departure),
            wish.Adults + wish.ChildrenAges.Count, wish.ChildrenAges.Count, wish.ChildrenAges, booking.SpecialRequests, GuestWillPay: true), ct);
    }

    public async Task<GuestStayChange> RequestAsync(Booking booking, StayWish wish, decimal? expectedTotal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(booking);
        ArgumentNullException.ThrowIfNull(wish);

        var waiting = await Changes(booking.OrgId, booking.Id).SingleOrDefaultAsync(change => change.ApprovedAt == null && change.RejectedAt == null, ct);
        if (waiting is not null)
        {
            if (!wish.IsAskedBy(waiting) || waiting.ProposedTotal != expectedTotal)
                throw AlreadyWaiting();

            await NotifyHostAsync(booking, waiting.Id, ct);
            return waiting;
        }

        var quote = await QuoteAsync(booking, wish, ct);
        if (expectedTotal != quote.NewTotal)
            throw Stale();

        var change = Draft(booking, wish, quote, clock.GetUtcNow().UtcDateTime);
        db.GuestStayChanges.Add(change);
        AskHost(domainEvents, booking, change.Id);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException error) when (IsAnotherWaiting(error))
        {
            throw AlreadyWaiting();
        }

        await NotifyHostAsync(booking, change.Id, ct);
        return change;
    }

    internal static GuestStayChange Draft(Booking booking, StayWish wish, BookingEditQuote quote, DateTime now) => new()
    {
        OrgId = booking.OrgId,
        BookingId = booking.Id,
        OriginalArrival = booking.CheckInDate,
        OriginalDeparture = booking.CheckOutDate,
        OriginalGuests = booking.NumberOfGuests,
        OriginalChildren = booking.NumberOfChildren,
        Arrival = Midnight(wish.Arrival),
        Departure = Midnight(wish.Departure),
        Adults = wish.Adults,
        ChildrenAges = [.. wish.ChildrenAges],
        OriginalTotal = quote.PreviousTotal,
        ProposedTotal = quote.NewTotal,
        Currency = quote.Currency,
        CreatedAt = now,
    };

    internal static void AskHost(IDomainEventRecorder events, Booking booking, Guid changeId) =>
        events.Record(DomainEventType.GuestStayChangeRequested, booking.Id,
            new GuestStayChangeRequestedPayload(booking.Id, booking.PropertyId, changeId), $"guest-stay-change:{changeId}", booking.OrgId);

    internal static bool IsAnotherWaiting(DbUpdateException error) =>
        error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: PendingIndex };

    internal static DomainConflictException AlreadyWaiting() => new("guest_stay_change_pending", "GuestStayChangePending");

    internal static DomainConflictException Stale() => new("guest_stay_change_stale", "GuestStayChangeStale");

    internal static DateTime Midnight(DateOnly date) => date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    private Task NotifyHostAsync(Booking booking, Guid changeId, CancellationToken ct) =>
        notifications.NotifyAsync(booking.OrgId, booking.PropertyId, booking.Id, changeId, IGuestStayChangeService.RequestedNotification, "booking.write", ct);

    private IQueryable<GuestStayChange> Changes(Guid orgId, Guid bookingId) => db.GuestStayChanges.AsNoTracking()
        .Where(change => change.BookingId == bookingId && change.OrgId == orgId);
}
