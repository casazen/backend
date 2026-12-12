using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed class ArrivalIdentityTodoReconciler(
    AppDbContext db,
    IInternalActivityService activities,
    IFeatureFlags flags,
    TimeProvider clock)
{
    public async Task ReconcileAsync(HostScope scope, CancellationToken ct)
    {
        var open = await db.InternalActivities.AsNoTracking()
            .Where(a => a.OrgId == scope.OrgId && a.ActivityType == nameof(ActivityType.CheckInArrivalFollowUp)
                && a.EntityType == InternalActivity.BookingEntityType && a.EntityId != null && a.CompletedAt == null)
            .InScope(scope)
            .Select(a => new { a.Id, BookingId = a.EntityId!.Value, a.Deadline })
            .ToListAsync(ct);
        var due = CheckInFollowUps.IdentityEnabled(flags)
            ? await CheckInFollowUps.DueAtArrivalAsync(db, flags, scope, clock.GetUtcNow().UtcDateTime, ct)
            : [];
        var desired = due.ToDictionary(a => a.Booking.Id, a => a.DueAt);
        var current = new HashSet<Guid>();
        foreach (var task in open)
        {
            if (desired.TryGetValue(task.BookingId, out var deadline) && deadline == task.Deadline)
                current.Add(task.BookingId);
            else
                await activities.CloseAsync(task.Id, InternalActivity.ClosedBySystem, ct);
        }

        foreach (var arrival in due.Where(a => !current.Contains(a.Booking.Id)))
        {
            await activities.CreateAsync(new CreateTodoRequest
            {
                Type = ActivityType.CheckInArrivalFollowUp,
                Action = ActivityAction.CopyCheckInLink,
                EntityType = InternalActivity.BookingEntityType,
                EntityId = arrival.Booking.Id,
                PropertyId = arrival.Booking.PropertyId,
                Urgency = ActivityUrgency.High,
                Deadline = arrival.DueAt,
                Reason = ComplianceMissingCodes.CheckInPendingAtArrival,
            }, ct);
        }
    }
}
