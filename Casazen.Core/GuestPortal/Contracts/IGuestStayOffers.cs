using Casazen.Core.Entities;
using Casazen.Core.GuestPortal.Events;
using Casazen.Core.Services;

namespace Casazen.Core.GuestPortal.Contracts;

public enum GuestStayOfferState
{
    Open,
    Accepted,

    /// <summary>The guest said yes, and somebody of the organization has to approve it: whoever offered it may no longer do it.</summary>
    WaitsForHost,
    Declined,
    Withdrawn,
    Expired,

    /// <summary>The stay, its price or the free nights changed after the offer: accepting it would give something else.</summary>
    Outdated,
}

public sealed record GuestStayOffer(GuestStayOfferMadePayload Terms, DateTime MadeAt, GuestStayOfferState State)
{
    private static readonly TimeSpan ToldFor = TimeSpan.FromDays(7);

    public Guid Id => Terms.OfferId;

    /// <summary><c>null</c> while the guest can still answer.</summary>
    public DateTime? ClosedAt { get; init; }

    /// <summary>Whoever was away when it ended still finds out how, for a week.</summary>
    public bool EndedLately(DateTime now) => ClosedAt is { } closedAt && now - closedAt <= ToldFor;

    public bool IsFor(StayWish wish)
    {
        ArgumentNullException.ThrowIfNull(wish);
        return Terms.Arrival == wish.Arrival && Terms.Departure == wish.Departure && Terms.Adults == wish.Adults && Terms.ChildrenAges.SequenceEqual(wish.ChildrenAges);
    }
}

public sealed record GuestStayOfferAnswer(GuestStayOfferState State, GuestStayChange? Change);

/// <summary>
/// The other dates CasaZen offers to a guest, at a price that holds until the offer ends. Nothing of the stay changes before the guest accepts. Off with the agents: nobody makes one.
/// </summary>
public interface IGuestStayOffers
{
    const string AcceptedNotification = "guest-stay-offer-accepted";

    /// <summary>The last one made for a stay: a new offer takes the place of the one before.</summary>
    Task<GuestStayOffer?> LatestAsync(Guid orgId, Guid bookingId, CancellationToken ct);

    /// <summary>When an offer made now would end, or <c>null</c> when the arrival is too close to leave the guest time to answer.</summary>
    Task<DateTime?> EndsAtAsync(Booking booking, StayWish wish, CancellationToken ct);

    Task<bool> CanReachAsync(Booking booking, CancellationToken ct);

    /// <summary>Making again the offer with the same identifier writes to the guest again and changes nothing else.</summary>
    Task<GuestStayOffer> MakeAsync(Booking booking, StayWish wish, BookingEditQuote quote, Guid offerId, string userId, CancellationToken ct);

    Task<GuestStayOfferAnswer> AcceptAsync(Booking booking, Guid offerId, CancellationToken ct);

    Task DeclineAsync(Guid orgId, Guid bookingId, Guid offerId, CancellationToken ct);

    Task WithdrawAsync(Guid orgId, Guid bookingId, Guid offerId, CancellationToken ct);
}
