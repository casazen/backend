using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Cleaning;

public static class BookingCleaningScheduleRules
{
    public const int NotesMaxLength = 1000;

    public const string NothingToMove = "booking_cleaning_nothing_to_move";

    public const string NothingToMoveMessageKey = "BookingCleaningNothingToMove";

    public const string StartInPast = "booking_cleaning_start_in_past";

    public const string StartInPastMessageKey = "BookingCleaningStartInPast";

    public const string AlreadyPlanned = "booking_cleaning_already_planned";

    public const string AlreadyPlannedMessageKey = "BookingCleaningAlreadyPlanned";

    // An answer of the supplier still waiting (another time, a quote) is settled on the intervention page before the date is moved.
    public static bool CanMove(ServiceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request is not { StartedAt: null, ProposedStartUtc: null, QuoteSentAt: null })
            return false;

        return request.Status switch
        {
            ServiceRequestStatus.PresoInCarico => true,
            ServiceRequestStatus.Richiesto => request.GroupId is null,
            _ => false,
        };
    }
}
