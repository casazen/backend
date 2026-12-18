using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Bookings.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Bookings.Services;

public sealed class BookingGuestSlotService(AppDbContext db, IStayGuestService stayGuests) : IBookingGuestSlotService
{
    public async Task<BookingGuestSlots?> GetAsync(Guid orgId, Guid bookingId, CancellationToken ct = default)
    {
        var booking = await db.Bookings.AsNoTracking()
            .Include(b => b.Property)
            .FirstOrDefaultAsync(b => b.Id == bookingId && b.OrgId == orgId, ct);
        if (booking is null)
            return null;

        var guests = await stayGuests.GetForBookingAsync(booking, ct);
        var awaitsOperator = await db.GuestCheckInSessions.Where(s => s.OrgId == orgId && s.BookingId == bookingId).Unanswered(db).AnyAsync(ct);
        return BookingGuestSlotRules.Of(
            booking.NumberOfGuests, guests, DateOnly.FromDateTime(booking.CheckInDate), FiscalDocumentRules.IsSwiss(booking.Property.Country),
            awaitsOperator, GuestCheckInService.MaskDocumentNumber);
    }
}
