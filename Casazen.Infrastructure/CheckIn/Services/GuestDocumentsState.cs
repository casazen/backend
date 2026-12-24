using Casazen.Core.Entities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.CheckIn.Services;

internal static class GuestDocumentsState
{
    public static async Task<bool> AreSentAsync(AppDbContext db, Guid orgId, Guid bookingId, CancellationToken ct) =>
        await db.GuestCheckInSessions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .AnyAsync(s => s.OrgId == orgId && s.BookingId == bookingId
                && (s.Status == GuestCheckInSessionStatus.Completo || s.Status == GuestCheckInSessionStatus.AlloggiatiInviato), ct)
        || await db.AlloggiatiWebReports.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .AnyAsync(r => r.OrgId == orgId && r.BookingId == bookingId
                && (r.Status == AlloggiatiWebStatus.Inviato || r.Status == AlloggiatiWebStatus.InviatoManualmente), ct);
}
