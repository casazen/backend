namespace Casazen.Core.GuestPortal.Events;

public sealed record GuestStayChangeRequestedPayload(Guid BookingId, Guid PropertyId, Guid StayChangeId);
