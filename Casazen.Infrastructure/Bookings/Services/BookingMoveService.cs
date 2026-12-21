using Casazen.Core.Authorization;
using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.Repositories;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Bookings.Services;

public sealed class BookingMoveService(
    AppDbContext db,
    ILogger<BookingMoveService> logger,
    TimeProvider? timeProvider = null,
    IDomainEventRecorder? domainEvents = null) : IBookingMoveService
{
    private static readonly AlloggiatiAttemptStatus[] SentOrOnItsWay =
    [
        AlloggiatiAttemptStatus.Reserved,
        AlloggiatiAttemptStatus.Sending,
        AlloggiatiAttemptStatus.Accepted,
        AlloggiatiAttemptStatus.PartiallyAccepted,
        AlloggiatiAttemptStatus.ToVerify,
    ];

    private static readonly ServiceRequestStatus[] OpenRequest =
        [ServiceRequestStatus.Richiesto, ServiceRequestStatus.PresoInCarico, ServiceRequestStatus.InCorso];

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<BookingMoveOptions?> GetTargetsAsync(HostScope scope, Guid bookingId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var booking = await db.Bookings.AsNoTracking().InScope(scope)
            .Include(b => b.Property)
            .FirstOrDefaultAsync(b => b.Id == bookingId, ct);
        if (booking is null)
            return null;

        var facts = await FactsOfAsync(booking, ct);
        var today = DateOnly.FromDateTime(_clock.TodayInRome());
        var candidates = await db.Properties.AsNoTracking().InScope(scope)
            .Where(p => p.Id != booking.PropertyId && !p.IsDeleted && p.RentalMode == RentalMode.Short)
            .OrderBy(p => p.Name)
            .Select(p => new { p.Id, p.Name, p.IsActive, p.Currency, p.MaxGuests })
            .ToListAsync(ct);

        var ids = candidates.Select(c => c.Id).ToList();
        var takenByStays = await db.Bookings.AsNoTracking()
            .Where(b => ids.Contains(b.PropertyId) && b.Id != booking.Id)
            .Where(PropertyOccupancy.BookingTakesNightIn(booking.CheckInDate, booking.CheckOutDate))
            .Where(CheckoutHolds.OccupiesDates(null))
            .Select(b => b.PropertyId)
            .Distinct()
            .ToListAsync(ct);
        var takenByBlocks = await db.CalendarBlocks.AsNoTracking()
            .Where(b => ids.Contains(b.PropertyId))
            .Where(PropertyOccupancy.BlockTakesNightIn(booking.CheckInDate, booking.CheckOutDate))
            .Select(b => b.PropertyId)
            .Distinct()
            .ToListAsync(ct);
        var taken = takenByStays.Concat(takenByBlocks).ToHashSet();

        var targets = candidates
            .Select(c =>
            {
                var refusal = BookingMoveRules.Refusal(facts, new BookingMoveTarget(c.Id, c.IsActive, true, c.Currency, c.MaxGuests), today);
                return new BookingMoveCandidate(c.Id, c.Name, refusal is null && !taken.Contains(c.Id), refusal);
            })
            .ToList();
        return new BookingMoveOptions(booking.Id, booking.PropertyId, BookingMoveRules.BookingRefusal(facts, today), targets);
    }

    public async Task<BookingMoved> MoveAsync(Guid orgId, Guid bookingId, Guid targetPropertyId, CancellationToken ct = default)
    {
        var current = await db.Bookings.AsNoTracking()
            .Where(b => b.Id == bookingId && b.OrgId == orgId)
            .Select(b => new { b.PropertyId })
            .FirstOrDefaultAsync(ct)
            ?? throw BookingNotFound(bookingId);
        if (current.PropertyId == targetPropertyId)
            throw new DomainRuleException(BookingMoveErrors.SameProperty, "BookingMoveSameProperty");

        // The iCal locks of both units in one order, then the lock of the booking that a change and a cancellation take: two moves in
        // opposite directions, or a move and a feed sync, never wait on each other.
        var feedLocks = new[] { current.PropertyId, targetPropertyId }
            .Order()
            .Select(id => (PostgresAdvisoryLocks.Scope.PropertyICalSync, id.ToString()));
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            [.. feedLocks, (PostgresAdvisoryLocks.Scope.BookingCancellation, bookingId.ToString("N"))]);

        var booking = await db.Bookings
            .Include(b => b.Property)
            .FirstOrDefaultAsync(b => b.Id == bookingId && b.OrgId == orgId, ct)
            ?? throw BookingNotFound(bookingId);
        await db.Entry(booking).ReloadAsync(ct);
        var from = booking.PropertyId;
        var target = await db.Properties
            .Where(p => p.Id == targetPropertyId && p.OrgId == orgId && !p.IsDeleted)
            .Select(p => new { p.Id, p.IsActive, p.RentalMode, p.Currency, p.MaxGuests })
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException($"Property {targetPropertyId} not found") { Code = "property_not_found", MessageKey = "PropertyNotFound" };

        var refusal = BookingMoveRules.Refusal(
            await FactsOfAsync(booking, ct),
            new BookingMoveTarget(target.Id, target.IsActive, target.RentalMode == RentalMode.Short, target.Currency, target.MaxGuests),
            DateOnly.FromDateTime(_clock.TodayInRome()));
        if (refusal is not null)
            throw Refused(refusal);

        await BookingRepository.LockPropertyDatesAsync(db, targetPropertyId, ct);
        if (await PropertyICalSyncService.HasOverlappingBlockAsync(db, targetPropertyId, booking.CheckInDate, booking.CheckOutDate, ct)
            || await BookingRepository.TakesNightsOfAnotherBookingAsync(db, booking.Id, targetPropertyId, booking.CheckInDate, booking.CheckOutDate, ct))
        {
            throw new DomainConflictException(BookingErrorCodes.DatesUnavailable, "BookingDatesUnavailable");
        }

        booking.PropertyId = targetPropertyId;
        booking.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await FollowTheStayAsync(orgId, booking.Id, from, targetPropertyId, ct);
        var openRequests = await db.ServiceRequests.CountAsync(r =>
            r.OrgId == orgId && r.BookingId == booking.Id && r.PropertyId == from && OpenRequest.Contains(r.Status), ct);

        await BookingEvents.RecordAsync(domainEvents, db, DomainEventType.BookingModified, booking, BookingEventOrigin.Host, ct);
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        logger.LogInformation(
            "Booking {BookingId} of org {OrgId} moved from property {FromPropertyId} to {ToPropertyId}; {OpenServiceRequests} open service requests stay on the first",
            booking.Id, orgId, from, targetPropertyId, openRequests);
        return new BookingMoved(booking.Id, from, targetPropertyId, booking.UpdatedAt, openRequests);
    }

    // What belongs to the stay and is still to come follows it: its cleaning, its conversation, the messages and the to-dos not done yet.
    // What already happened (documents, records sent, reviews) keeps the unit it was made for. Requests to suppliers are not moved: a
    // supplier may have accepted the job at the first address, so the host decides; the count is answered for that.
    private async Task FollowTheStayAsync(Guid orgId, Guid bookingId, Guid from, Guid to, CancellationToken ct)
    {
        foreach (var cleaning in await db.StayCleanings.Where(c => c.OrgId == orgId && c.BookingId == bookingId && c.PropertyId == from).ToListAsync(ct))
            cleaning.PropertyId = to;
        foreach (var thread in await db.GuestThreads.Where(t => t.OrgId == orgId && t.BookingId == bookingId && t.PropertyId == from).ToListAsync(ct))
            thread.PropertyId = to;
        foreach (var message in await db.ScheduledMessages
                     .Where(m => m.OrgId == orgId && m.BookingId == bookingId && m.PropertyId == from
                         && (m.Status == ScheduledMessageStatus.Scheduled || m.Status == ScheduledMessageStatus.Blocked || m.Status == ScheduledMessageStatus.Failed))
                     .ToListAsync(ct))
            message.PropertyId = to;
        foreach (var activity in await db.InternalActivities
                     .Where(a => a.OrgId == orgId && a.BookingId == bookingId && a.PropertyId == from
                         && (a.Status == InternalActivity.StatusPending || a.Status == InternalActivity.StatusInProgress))
                     .ToListAsync(ct))
            activity.PropertyId = to;
        foreach (var block in await db.CalendarBlocks.Where(b => b.BookingId == bookingId && b.PropertyId == from).ToListAsync(ct))
            block.PropertyId = to;
    }

    private async Task<BookingMoveFacts> FactsOfAsync(Booking booking, CancellationToken ct)
    {
        var reported = await db.AlloggiatiSendAttempts
            .AnyAsync(a => a.OrgId == booking.OrgId && a.BookingId == booking.Id && SentOrOnItsWay.Contains(a.Status), ct);
        var mirrored = await db.OctorateBookingSyncs.AnyAsync(s => s.OrgId == booking.OrgId && s.BookingId == booking.Id, ct);
        return BookingMoveFacts.Of(booking, reported, mirrored);
    }

    private static NotFoundException BookingNotFound(Guid bookingId) =>
        new($"Booking {bookingId} not found") { Code = "booking_not_found", MessageKey = "BookingNotFound" };

    private static DomainException Refused(string code) => code switch
    {
        BookingMoveErrors.SameProperty => new DomainRuleException(code, "BookingMoveSameProperty"),
        BookingMoveErrors.NotMovable => new DomainConflictException(code, "BookingMoveNotMovable"),
        BookingMoveErrors.OnChannel => new DomainConflictException(code, "BookingMoveOnChannel"),
        BookingMoveErrors.AlreadyReported => new DomainConflictException(code, "BookingMoveAlreadyReported"),
        BookingMoveErrors.TargetInactive => new DomainRuleException(code, "BookingMoveTargetInactive"),
        BookingMoveErrors.CurrencyMismatch => new DomainRuleException(code, "BookingMoveCurrencyMismatch"),
        BookingMoveErrors.CapacityExceeded => new DomainRuleException(code, "BookingMoveCapacityExceeded"),
        _ => new DomainRuleException(code, "BookingMoveNotMovable"),
    };
}
