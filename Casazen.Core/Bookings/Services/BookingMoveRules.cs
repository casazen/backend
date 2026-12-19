using Casazen.Core.Entities;
using Casazen.Core.Services;

namespace Casazen.Core.Bookings.Services;

public static class BookingMoveErrors
{
    public const string SameProperty = "booking_move_same_property";
    public const string NotMovable = "booking_move_not_movable";
    public const string OnChannel = "booking_move_on_channel";
    public const string TargetInactive = "booking_move_target_inactive";
    public const string CurrencyMismatch = "booking_move_currency_mismatch";
    public const string CapacityExceeded = "booking_move_capacity_exceeded";
    public const string AlreadyReported = "booking_move_already_reported";
}

public sealed record BookingMoveFacts(
    Guid PropertyId,
    BookingStatus Status,
    DateTime? NoShowAt,
    DateOnly Arrival,
    BookingSource Source,
    string? OctorateReservationId,
    Guid? ICalFeedId,
    int Guests,
    string Currency,
    bool ReportedToPolice = false,
    bool MirroredOnChannelManager = false)
{
    public static BookingMoveFacts Of(Booking booking, bool reportedToPolice, bool mirroredOnChannelManager)
    {
        ArgumentNullException.ThrowIfNull(booking);
        return new BookingMoveFacts(
            booking.PropertyId, booking.Status, booking.NoShowAt, DateOnly.FromDateTime(booking.CheckInDate), booking.Source,
            booking.OctorateReservationId, booking.ICalFeedId, booking.NumberOfGuests, StayCurrency.ForProperty(booking.Property),
            reportedToPolice, mirroredOnChannelManager);
    }
}

public sealed record BookingMoveTarget(Guid PropertyId, bool Active, bool ShortRent, string Currency, int MaxGuests);

// Moving a stay keeps its dates, price and guests: only the unit changes, so the money and the documents already made stay true.
public static class BookingMoveRules
{
    public static string? Refusal(BookingMoveFacts booking, BookingMoveTarget target, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(booking);
        ArgumentNullException.ThrowIfNull(target);

        if (booking.PropertyId == target.PropertyId)
            return BookingMoveErrors.SameProperty;
        if (BookingRefusal(booking, today) is { } refusal)
            return refusal;
        if (!target.Active || !target.ShortRent)
            return BookingMoveErrors.TargetInactive;
        if (!string.Equals(StayCurrency.Normalize(target.Currency), booking.Currency, StringComparison.Ordinal))
            return BookingMoveErrors.CurrencyMismatch;
        if (target.MaxGuests > 0 && booking.Guests > target.MaxGuests)
            return BookingMoveErrors.CapacityExceeded;
        return null;
    }

    public static string? BookingRefusal(BookingMoveFacts booking, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(booking);

        if (booking.Status != BookingStatus.Confirmed || booking.NoShowAt is not null || booking.Arrival < today)
            return BookingMoveErrors.NotMovable;
        // A stay a channel or a calendar feed holds lives on the unit the channel booked: moving it here only would leave the two calendars apart.
        if (IsHeldOutside(booking))
            return BookingMoveErrors.OnChannel;
        // The police record names the structure of the unit: once it is sent or on its way, the stay is where the record says.
        if (booking.ReportedToPolice)
            return BookingMoveErrors.AlreadyReported;
        return null;
    }

    public static bool IsHeldOutside(BookingMoveFacts booking)
    {
        ArgumentNullException.ThrowIfNull(booking);
        return FiscalCopy.IsOtaBookingSource(booking.Source)
            || !string.IsNullOrWhiteSpace(booking.OctorateReservationId)
            || booking.ICalFeedId is not null
            || booking.MirroredOnChannelManager;
    }
}
