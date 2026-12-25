using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Cleaning.Contracts;

public enum BookingCleaningAssignOutcome
{
    Created,
    Unchanged,
    Reassigned,
}

public sealed record BookingCleaningCandidate(
    Guid SupplierOrgId,
    string Name,
    bool Own,
    bool IsDefault,
    int? AgreedPriceCents = null,
    bool? Free = null,
    DateTime? FreeFrom = null);

public sealed record BookingCleaningState(Guid ServiceRequestId, ServiceRequestStatus Status, Guid SupplierOrgId, string? SupplierName);

public sealed record BookingCleaningOptions(
    Guid BookingId,
    Guid PropertyId,
    DateTime CheckOutDate,
    BookingCleaningState? Cleaning,
    IReadOnlyList<BookingCleaningCandidate> Candidates,
    DateTime? SuggestedStart = null,
    int? DurationMinutes = null,
    string? Currency = null);

// What the person changed before sending: the time on the clock of the property and the notes for the supplier.
// AskPrice: with no price agreed for the house, the supplier is asked for one before it can take the job.
public sealed record BookingCleaningDetails(DateTime? LocalStart = null, string? Notes = null, bool AskPrice = false);

public sealed record BookingCleaningAssignment(BookingCleaningAssignOutcome Outcome, BookingCleaningState Cleaning);

// The caller has already checked the booking is in its scope and that it may write service requests on its property; every read and write is
// for orgId only, so a booking of another org is not found.
public interface IBookingCleaningAssignmentService
{
    Task<BookingCleaningOptions> GetOptionsAsync(
        Guid orgId, Guid bookingId, CancellationToken cancellationToken = default, DateTime? localStart = null);

    Task<BookingCleaningAssignment> AssignAsync(
        Guid orgId,
        Guid bookingId,
        Guid supplierOrgId,
        string userId,
        CancellationToken cancellationToken = default,
        BookingCleaningDetails? details = null);
}
