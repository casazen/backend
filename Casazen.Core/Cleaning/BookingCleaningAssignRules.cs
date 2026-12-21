using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Cleaning;

public enum BookingCleaningAssignStep
{
    Create,
    Unchanged,
    Reassign,
    Refuse,
}

public sealed record BookingCleaningCurrent(Guid ServiceRequestId, Guid SupplierOrgId, ServiceRequestStatus Status, DateTime CreatedAt);

public sealed record BookingCleaningAssignDecision(BookingCleaningAssignStep Step, string? Code = null);

public static class BookingCleaningAssignRules
{
    public const string AlreadyAssigned = "booking_cleaning_already_assigned";

    public const string AlreadyAssignedMessageKey = "BookingCleaningAlreadyAssigned";

    public const string BookingNotFound = "booking_not_found";

    public const string BookingNotFoundMessageKey = "BookingNotFound";

    public const string StayNotDue = "booking_cleaning_stay_not_due";

    public const string StayNotDueMessageKey = "BookingCleaningStayNotDue";

    // A refused or cancelled cleaning no longer covers the departure: the host asks again, as on the interventions page.
    public static bool Covers(ServiceRequestStatus status) =>
        status is not (ServiceRequestStatus.Annullato or ServiceRequestStatus.Rifiutato);

    public static BookingCleaningCurrent? CurrentOf(IEnumerable<BookingCleaningCurrent> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);
        return requests
            .Where(r => Covers(r.Status))
            .OrderByDescending(r => r.CreatedAt)
            .ThenByDescending(r => r.ServiceRequestId)
            .FirstOrDefault();
    }

    // Moving a cleaning already sent to another supplier is the reassignment of the interventions page, under the same flag; without it the
    // host keeps the supplier it chose and the dashboard says so.
    public static BookingCleaningAssignDecision Decide(BookingCleaningCurrent? current, Guid supplierOrgId, bool reassignEnabled)
    {
        if (current is null)
            return new BookingCleaningAssignDecision(BookingCleaningAssignStep.Create);

        if (current.SupplierOrgId == supplierOrgId)
            return new BookingCleaningAssignDecision(BookingCleaningAssignStep.Unchanged);

        return reassignEnabled
            ? new BookingCleaningAssignDecision(BookingCleaningAssignStep.Reassign)
            : new BookingCleaningAssignDecision(BookingCleaningAssignStep.Refuse, AlreadyAssigned);
    }
}
