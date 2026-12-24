using Casazen.Core.Cleaning;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Cleaning.Services;

public sealed class BookingCleaningScheduleService(
    AppDbContext db,
    IServiceRequestService serviceRequests,
    IInternalActivityService activities,
    ISupplierAgendaService agenda,
    ServiceRequestNotifier notifier,
    TimeProvider timeProvider,
    ILogger<BookingCleaningScheduleService> logger) : IBookingCleaningScheduleService
{
    public async Task<BookingCleaningSchedule> GetAsync(
        Guid orgId, Guid bookingId, DateTime? localStart, CancellationToken cancellationToken = default)
    {
        var stay = await BookingCleaningReader.StayAsync(db, orgId, bookingId, cancellationToken);
        var request = await RequestToMoveAsync(orgId, bookingId, cancellationToken);
        var zone = RomeCalendar.ZoneOf(stay.Timezone);
        var setup = await BookingCleaningReader.ActiveSetupAsync(db, orgId, stay.PropertyId, cancellationToken);
        var suggested = await CleaningAutomationService.StartForAsync(db, orgId, stay, setup, cancellationToken);
        var duration = DurationOf(request, setup);
        var start = localStart is { } asked ? BookingCleaningReader.ToUtc(asked, zone) : suggested;
        var freeFrom = await BookingCleaningReader.FreeFromAsync(agenda, request.SupplierOrgId, start, duration, request.Id, cancellationToken);
        var checkIn = await db.Bookings.AsNoTracking()
            .Where(b => b.Id == bookingId && b.OrgId == orgId)
            .Select(b => b.CheckInDate)
            .FirstAsync(cancellationToken);

        return new BookingCleaningSchedule(
            bookingId,
            stay.PropertyId,
            await BookingCleaningReader.StateAsync(db, request.Id, request.Status, request.SupplierOrgId, cancellationToken),
            request.ScheduledStartUtc is { } current ? TimeZoneInfo.ConvertTimeFromUtc(current, zone) : null,
            TimeZoneInfo.ConvertTimeFromUtc(suggested, zone),
            checkIn,
            stay.CheckOutDate,
            duration,
            BookingCleaningScheduleRules.CanMove(request),
            freeFrom == start);
    }

    public async Task<BookingCleaningMove> MoveAsync(
        Guid orgId, Guid bookingId, DateTime localStart, string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var stay = await BookingCleaningReader.StayAsync(db, orgId, bookingId, cancellationToken);
        if (!CleaningAutomationService.IsDue(stay))
            throw new DomainRuleException(BookingCleaningAssignRules.StayNotDue, BookingCleaningAssignRules.StayNotDueMessageKey);

        var zone = RomeCalendar.ZoneOf(stay.Timezone);
        var start = BookingCleaningReader.FutureStart(localStart, zone, timeProvider);
        ServiceRequest request;
        bool moved;

        // The lock of the automatic cleaning of the stay: a second click waits, finds the new time and tells the supplier nothing more.
        await using (var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
                         db, cancellationToken, CleaningAutomationService.StayLock(bookingId)))
        {
            request = await RequestToMoveAsync(orgId, bookingId, cancellationToken);
            moved = request.ScheduledStartUtc != start;
            if (moved)
            {
                var setup = await BookingCleaningReader.ActiveSetupAsync(db, orgId, stay.PropertyId, cancellationToken);
                request = await serviceRequests.RescheduleAsHostAsync(
                    request.Id, orgId, start, start.AddMinutes(DurationOf(request, setup)), cancellationToken, acceptedCleaning: true);
            }

            await FollowedByHostAsync(orgId, stay, cancellationToken);
            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);
        }

        await CloseDateChangedAsync(orgId, bookingId, userId, cancellationToken);
        if (moved)
        {
            var told = await db.ServiceRequests
                .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
                .AsNoTracking()
                .Include(r => r.Property)
                .FirstAsync(r => r.Id == request.Id && r.OrgId == orgId, cancellationToken);
            await notifier.NotifyCleaningTimeAsync(told, TimeZoneInfo.ConvertTimeFromUtc(start, zone), cancellationToken);
        }

        logger.LogInformation(
            "Cleaning {RequestId} of stay {BookingId} of org {OrgId}: time chosen by {UserId}, moved {Moved}",
            request.Id, bookingId, orgId, userId, moved);
        return new BookingCleaningMove(
            moved ? BookingCleaningMoveOutcome.Moved : BookingCleaningMoveOutcome.Unchanged,
            await BookingCleaningReader.StateAsync(db, request.Id, request.Status, request.SupplierOrgId, cancellationToken),
            TimeZoneInfo.ConvertTimeFromUtc(start, zone));
    }

    public async Task<BookingCleaningCancelOutcome> CancelAsync(
        Guid orgId, Guid bookingId, string reason, string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        await BookingCleaningReader.StayAsync(db, orgId, bookingId, cancellationToken);

        BookingCleaningCancelOutcome outcome;
        await using (var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
                         db, cancellationToken, CleaningAutomationService.StayLock(bookingId)))
        {
            var current = await BookingCleaningReader.CurrentAsync(db, orgId, bookingId, cancellationToken);
            if (current is null)
            {
                var cancelled = await BookingCleaningReader.Requests(db, orgId, bookingId)
                    .AnyAsync(r => r.Status == ServiceRequestStatus.Annullato, cancellationToken);
                if (!cancelled)
                    throw NothingToMove(bookingId);
                outcome = BookingCleaningCancelOutcome.AlreadyCancelled;
            }
            else
            {
                await serviceRequests.CancelAsHostAsync(current.ServiceRequestId, orgId, reason, cancellationToken);
                outcome = BookingCleaningCancelOutcome.Cancelled;
            }

            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);
        }

        await CloseDateChangedAsync(orgId, bookingId, userId, cancellationToken);
        return outcome;
    }

    public async Task<BookingCleaningSelfPlan> PlanOwnAsync(
        Guid orgId, Guid bookingId, DateTime? localStart, string? notes, string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var stay = await BookingCleaningReader.StayAsync(db, orgId, bookingId, cancellationToken);
        if (!CleaningAutomationService.IsDue(stay))
            throw new DomainRuleException(BookingCleaningAssignRules.StayNotDue, BookingCleaningAssignRules.StayNotDueMessageKey);

        var zone = RomeCalendar.ZoneOf(stay.Timezone);
        InternalActivity plan;
        await using (var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
                         db, cancellationToken, CleaningAutomationService.StayLock(bookingId)))
        {
            if (await BookingCleaningReader.CurrentAsync(db, orgId, bookingId, cancellationToken) is not null)
                throw new DomainConflictException(BookingCleaningScheduleRules.AlreadyPlanned, BookingCleaningScheduleRules.AlreadyPlannedMessageKey);

            var planned = await db.InternalActivities.AsNoTracking()
                .Where(a => a.OrgId == orgId
                            && a.BookingId == bookingId
                            && a.Action == null
                            && a.ActivityType == InternalActivity.CleaningActivityType
                            && a.Status != InternalActivity.StatusCancelled
                            && !string.IsNullOrWhiteSpace(a.StaffUserId))
                .OrderBy(a => a.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);
            if (planned is not null && planned.StaffUserId != userId)
                throw new DomainConflictException(BookingCleaningScheduleRules.AlreadyPlanned, BookingCleaningScheduleRules.AlreadyPlannedMessageKey);

            if (planned is null)
            {
                var setup = await BookingCleaningReader.ActiveSetupAsync(db, orgId, stay.PropertyId, cancellationToken);
                var start = localStart is { } asked
                    ? BookingCleaningReader.FutureStart(asked, zone, timeProvider)
                    : await CleaningAutomationService.StartForAsync(db, orgId, stay, setup, cancellationToken);
                planned = await activities.CreateActivityAsync(
                    stay.PropertyId,
                    userId,
                    InternalActivity.CleaningActivityType,
                    start,
                    bookingId: bookingId,
                    notes: string.IsNullOrWhiteSpace(notes) ? null : notes.Trim(),
                    createdByUserId: userId);
            }

            plan = planned;
            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);
        }

        await CleaningAutomationService.CloseCleaningDueAsync(db, activities, orgId, bookingId, cancellationToken);
        return new BookingCleaningSelfPlan(plan.Id, TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(plan.ScheduledAt, DateTimeKind.Utc), zone));
    }

    // The key keeps the time the stay asks for, not the one the person chose: the next change of the booking is compared with it, so the
    // automation neither asks again about this date nor puts the cleaning back.
    private async Task FollowedByHostAsync(Guid orgId, CleaningAutomationService.StayFacts stay, CancellationToken cancellationToken)
    {
        var key = await db.StayCleanings.FirstOrDefaultAsync(c => c.OrgId == orgId && c.BookingId == stay.BookingId, cancellationToken);
        if (key is null)
            return;

        var setup = await db.PropertyCleaningSetups.AsNoTracking()
            .FirstOrDefaultAsync(s => s.OrgId == orgId && s.PropertyId == stay.PropertyId, cancellationToken);
        key.ScheduledStartUtc = await CleaningAutomationService.StartForAsync(db, orgId, stay, setup, cancellationToken);
        key.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken);
    }

    private Task CloseDateChangedAsync(Guid orgId, Guid bookingId, string userId, CancellationToken cancellationToken) =>
        CleaningAutomationService.CloseStayTodosAsync(
            db, activities, orgId, bookingId, ActivityType.CleaningDateChanged, userId, cancellationToken);

    private async Task<ServiceRequest> RequestToMoveAsync(Guid orgId, Guid bookingId, CancellationToken cancellationToken)
    {
        var current = await BookingCleaningReader.CurrentAsync(db, orgId, bookingId, cancellationToken) ?? throw NothingToMove(bookingId);
        return await BookingCleaningReader.Requests(db, orgId, bookingId).FirstAsync(r => r.Id == current.ServiceRequestId, cancellationToken);
    }

    private static int DurationOf(ServiceRequest request, PropertyCleaningSetup? setup) =>
        request is { ScheduledStartUtc: { } from, ScheduledEndUtc: { } to } && to > from
            ? (int)(to - from).TotalMinutes
            : CleaningSchedule.DurationOf(setup?.DurationMinutes);

    private static NotFoundException NothingToMove(Guid bookingId) =>
        new($"Booking {bookingId} has no cleaning to move")
        {
            Code = BookingCleaningScheduleRules.NothingToMove,
            MessageKey = BookingCleaningScheduleRules.NothingToMoveMessageKey,
        };
}
