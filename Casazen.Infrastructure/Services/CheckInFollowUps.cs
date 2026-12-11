using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

internal static class CheckInFollowUps
{
    public static async Task<List<Booking>> MissingAsync(AppDbContext db, IStayGuestService guests,
        DateTime today, HostScope? scope, CancellationToken ct)
    {
        var lastArrival = today.AddDays(2);
        var query = db.Bookings.AsNoTracking().Where(OpenableStayRules.CanShow)
            .Where(b => b.Status == BookingStatus.Confirmed && b.NoShowAt == null && b.ArrivedAt == null &&
                b.CheckInDate >= today && b.CheckInDate <= lastArrival &&
                !db.AlloggiatiWebReports.Any(r => r.BookingId == b.Id &&
                    (r.Status == AlloggiatiWebStatus.Inviato || r.Status == AlloggiatiWebStatus.InviatoManualmente)));
        if (scope is not null)
            query = query.Where(b => b.OrgId == scope.OrgId).InScope(scope);

        var bookings = await query.Include(b => b.Property).Include(b => b.Guest).ToListAsync(ct);
        if (bookings.Count == 0) return [];
        var records = await guests.GetForBookingsAsync(bookings, ct);
        return bookings.Where(b => !SwissGuestRecordRules.HasAllGuests(b, records[b.Id])
            && !GuestCheckInReminderActions.NeedsDocument(b, records[b.Id])).ToList();
    }
}
