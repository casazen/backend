namespace Casazen.Core.Cleaning.Contracts;

public enum BookingCleaningMoveOutcome
{
    Moved,
    Unchanged,
}

public enum BookingCleaningCancelOutcome
{
    Cancelled,
    AlreadyCancelled,
}

public sealed record BookingCleaningSchedule(
    Guid BookingId,
    Guid PropertyId,
    BookingCleaningState Cleaning,
    DateTime? CurrentStart,
    DateTime SuggestedStart,
    DateTime CheckInDate,
    DateTime CheckOutDate,
    int DurationMinutes,
    bool CanMove,
    bool SupplierFree);

public sealed record BookingCleaningMove(BookingCleaningMoveOutcome Outcome, BookingCleaningState Cleaning, DateTime Start);

public sealed record BookingCleaningSelfPlan(Guid ActivityId, DateTime Start);

// Times are on the clock of the property. The caller has already checked the booking is in its scope and that it may write service requests on
// its property; every read and write is for orgId only.
public interface IBookingCleaningScheduleService
{
    Task<BookingCleaningSchedule> GetAsync(Guid orgId, Guid bookingId, DateTime? localStart, CancellationToken cancellationToken = default);

    Task<BookingCleaningMove> MoveAsync(Guid orgId, Guid bookingId, DateTime localStart, string userId, CancellationToken cancellationToken = default);

    Task<BookingCleaningCancelOutcome> CancelAsync(
        Guid orgId, Guid bookingId, string reason, string userId, CancellationToken cancellationToken = default);

    Task<BookingCleaningSelfPlan> PlanOwnAsync(
        Guid orgId, Guid bookingId, DateTime? localStart, string? notes, string userId, CancellationToken cancellationToken = default);
}
