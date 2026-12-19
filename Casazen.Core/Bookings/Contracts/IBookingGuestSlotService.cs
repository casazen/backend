using Casazen.Core.Bookings.Services;

namespace Casazen.Core.Bookings.Contracts;

public interface IBookingGuestSlotService
{
    Task<BookingGuestSlots?> GetAsync(Guid orgId, Guid bookingId, CancellationToken ct = default);
}
