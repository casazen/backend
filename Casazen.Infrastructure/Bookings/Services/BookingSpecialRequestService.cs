using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Bookings.Services;

public sealed class BookingSpecialRequestService(AppDbContext db, IInternalActivityService activities) : IBookingSpecialRequestService
{
    public async Task<bool> MarkHandledAsync(Guid orgId, Guid bookingId, string userId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var open = await db.InternalActivities.AsNoTracking()
            .Where(a => a.OrgId == orgId
                        && a.EntityType == InternalActivity.BookingEntityType
                        && a.EntityId == bookingId
                        && a.ActivityType == nameof(ActivityType.BookingSpecialRequest)
                        && a.CompletedAt == null)
            .Select(a => a.Id)
            .ToListAsync(ct);
        foreach (var id in open)
            await activities.CloseAsync(id, userId, ct);
        return open.Count > 0;
    }
}
