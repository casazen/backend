using Casazen.Core.Entities;
using Casazen.Core.Services;

namespace Casazen.Core.GuestPortal.Contracts;

/// <param name="ChildrenAges">One age for each child: their number is the number of children.</param>
public sealed record StayWish(DateOnly Arrival, DateOnly Departure, int Adults, IReadOnlyList<int> ChildrenAges)
{
    public static StayWish Of(GuestStayChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return new(DateOnly.FromDateTime(change.Arrival), DateOnly.FromDateTime(change.Departure), change.Adults, change.ChildrenAges);
    }

    public bool IsAskedBy(GuestStayChange change)
    {
        var asked = Of(change);
        return asked.Arrival == Arrival && asked.Departure == Departure && asked.Adults == Adults && asked.ChildrenAges.SequenceEqual(ChildrenAges);
    }
}

/// <summary>The change of a direct stay before its arrival: its price today, and the request that waits for the host or for a routine.</summary>
public interface IGuestStayChangeService
{
    const string RequestedNotification = "guest-stay-change-requested";

    bool IsOpen(Booking booking);

    Task<GuestStayChange?> LatestAsync(Guid orgId, Guid bookingId, CancellationToken ct);

    Task<BookingEditQuote> QuoteAsync(Booking booking, StayWish wish, CancellationToken ct);

    /// <summary>Asking the same thing again returns the request that is already waiting.</summary>
    Task<GuestStayChange> RequestAsync(Booking booking, StayWish wish, decimal? expectedTotal, CancellationToken ct);
}
