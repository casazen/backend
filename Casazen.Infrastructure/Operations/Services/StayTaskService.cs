using Casazen.Core.Authorization;
using Casazen.Core.GuestPortal;
using Casazen.Core.Operations.Contracts;
using Casazen.Core.Operations.Services;
using Casazen.Core.Platform;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Operations.Services;

public sealed class StayTaskService(AppDbContext db, IStayJourneyService journeys, OutsideDelivery? delivery = null) : IStayTaskService
{
    public async Task<StayTaskPage> ListAsync(
        Guid orgId, HostScope scope, DateOnly from, DateOnly to, StayTaskWho who, IReadOnlySet<string>? types, Guid? propertyId, CancellationToken ct = default)
    {
        var entries = (await journeys.ListAsync(orgId, scope, from, to, propertyId, includeClosed: false, ct)).Where(e => !e.Booking.Cancelled).ToList();
        var byId = entries.ToDictionary(e => e.Booking.BookingId);
        var ids = byId.Keys.ToList();
        var tasks = entries.SelectMany(StayTaskRules.FromJourney)
            .Where(t => (delivery ?? OutsideDelivery.Default).Real || !StayTaskRules.IsAlloggiatiSend(t))
            .ToList();
        // Of a stay already begun only the cleaning is still work: without one the home is uncovered when the guest leaves.
        tasks.AddRange((await journeys.InHouseAsync(orgId, scope, from, propertyId, ct)).SelectMany(StayTaskRules.FromJourney)
            .Where(t => t.Type == StayTaskTypes.Cleaning));

        var extras = await db.GuestHostExtraOrders.AsNoTracking()
            .Where(o => o.OrgId == orgId && ids.Contains(o.BookingId) && o.Status == GuestHostExtraStatus.Requested)
            .Select(o => new { o.Id, o.BookingId, o.Name, o.CreatedAt })
            .ToListAsync(ct);
        tasks.AddRange(extras.Select(o =>
        {
            var entry = byId[o.BookingId];
            return new StayTask($"{StayTaskTypes.ExtraRequest}:{o.Id}", StayTaskTypes.ExtraRequest, entry.Booking, entry.Booking.ArrivalAtUtc, StayActor.Host,
                entry.Journey.ArrivalBlocked, new StayStepText("task_extra_request", [o.Name]), o.Id);
        }));

        var conflicts = await db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == orgId && ids.Contains(b.Id) && b.OtaReviewReason != null)
            .Select(b => b.Id)
            .ToListAsync(ct);
        tasks.AddRange(conflicts.Select(id =>
        {
            var entry = byId[id];
            return new StayTask($"{StayTaskTypes.Conflict}:{id}", StayTaskTypes.Conflict, entry.Booking, entry.Booking.ArrivalAtUtc, StayActor.Host,
                entry.Journey.ArrivalBlocked, new StayStepText("task_conflict", []), null);
        }));

        return StayTaskRules.Page(from, to, tasks, who, types);
    }
}
