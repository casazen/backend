using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities;
using Casazen.Core.Regulatory;
using Casazen.Core.TouristTax;
using Casazen.Core.Utilities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Bookings.Services;

public sealed class BookingGuestSlotService(AppDbContext db, IStayGuestService stayGuests, TimeProvider? clock = null) : IBookingGuestSlotService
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
        var swiss = FiscalDocumentRules.IsSwiss(booking.Property.Country);
        var slots = BookingGuestSlotRules.Of(
            booking.NumberOfGuests, guests, DateOnly.FromDateTime(booking.CheckInDate), swiss,
            awaitsOperator, GuestCheckInService.MaskDocumentNumber);
        var italian = TouristTaxComune.IsItalianCountry(booking.Property.Country?.Trim());
        return slots with { AlloggiatiStatus = italian ? await AlloggiatiStatusOfAsync(booking, ct) : null };
    }

    private async Task<AlloggiatiWebStatus?> AlloggiatiStatusOfAsync(Booking booking, CancellationToken ct)
    {
        if (!AlloggiatiStatusRules.IsDue(booking))
            return null;

        var reports = await db.AlloggiatiWebReports.AsNoTracking()
            .Where(r => r.OrgId == booking.OrgId && r.BookingId == booking.Id)
            .ToListAsync(ct);
        return AlloggiatiStatusRules.Effective(
            AlloggiatiStatusRules.SlotReport(reports, booking.GuestId)?.Status,
            booking.CheckInDate,
            (clock ?? TimeProvider.System).TodayInRome());
    }
}
