namespace Casazen.Core.Bookings.Contracts;

public interface IBookingSpecialRequestService
{
    Task<bool> MarkHandledAsync(Guid orgId, Guid bookingId, string userId, CancellationToken ct = default);
}
