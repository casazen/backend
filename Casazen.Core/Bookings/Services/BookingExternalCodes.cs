namespace Casazen.Core.Bookings.Services;

public static class BookingExternalCodes
{
    // An iCal UID is a technical id of the feed, not a code the channel shows: only an imported reservation has one. Until the channel's
    // own code arrives, the channel manager's reservation id is the reference the host can quote.
    public static string? Of(string? externalId, Guid? icalFeedId, string? octorateReservationId = null)
    {
        if (icalFeedId is null && !string.IsNullOrWhiteSpace(externalId))
            return externalId.Trim();
        return string.IsNullOrWhiteSpace(octorateReservationId) ? null : octorateReservationId.Trim();
    }
}
