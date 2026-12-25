using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.Services;

namespace Casazen.Core.GuestPortal.Events;

/// <param name="OfferedBy">Who takes the responsibility for it: with the offer accepted, the stay changes with this person's permissions as they are on that day.</param>
/// <param name="Money">What the person agreed the price difference would do. A refund bigger than this waits for the host.</param>
public sealed record GuestStayOfferMadePayload(
    Guid BookingId,
    Guid PropertyId,
    Guid OfferId,
    DateOnly OriginalArrival,
    DateOnly OriginalDeparture,
    int OriginalGuests,
    int OriginalChildren,
    DateOnly Arrival,
    DateOnly Departure,
    int Adults,
    IReadOnlyList<int> ChildrenAges,
    decimal PreviousTotal,
    decimal NewTotal,
    string Currency,
    BookingSettlementAction Money,
    decimal MoneyAmount,
    DateTime ExpiresAt,
    string OfferedBy);

public sealed record GuestStayOfferClosedPayload(Guid BookingId, Guid PropertyId, Guid OfferId, GuestStayOfferState State);
