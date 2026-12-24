using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Events;

/// <summary>Ask for confirmation. Only the supplier can declare the work completed.</summary>
public sealed class CleaningCompletionHandler(AppDbContext db, ServiceRequestNotifier notifier, IFeatureFlags flags)
    : IEventHandler<DomainEvent>
{
    private static IQueryable<ServiceRequest> Open(AppDbContext db) =>
        db.ServiceRequests.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.Category == ServiceCategories.Cleaning
                && (r.Status == ServiceRequestStatus.PresoInCarico || r.Status == ServiceRequestStatus.InCorso)
                && db.StayCleanings.IgnoreQueryFilters().Any(c => c.ServiceRequestId == r.Id
                    && c.OrgId == r.OrgId && c.BookingId == r.BookingId));

    // The hourly reminders job holds the run lock. An escalation needs a dispatched reminder for the same slot.
    internal static async Task ScheduleAsync(AppDbContext db, DateTime now, CancellationToken ct)
    {
        var since = now.AddDays(-1);
        var cutoff = now.AddHours(-1);
        var events = db.OutboxEvents.IgnoreQueryFilters().AsNoTracking();
        var due = await Open(db)
            .Where(r => r.ScheduledEndUtc > since && r.ScheduledEndUtc <= now)
            .Where(r => !events.Any(e => e.OrgId == r.OrgId && e.EntityId == r.Id && e.OccurredAt >= r.ScheduledEndUtc
                && (e.EventType == DomainEventType.CleaningCompletionEscalation
                    || (e.EventType == DomainEventType.CleaningCompletionReminder
                        && (e.DispatchedAt == null || e.DispatchedAt > cutoff)))))
            .OrderBy(r => r.ScheduledEndUtc).ThenBy(r => r.Id)
            .Select(r => new
            {
                r.Id,
                r.OrgId,
                r.BookingId,
                r.PropertyId,
                End = r.ScheduledEndUtc!.Value,
                Reminded = events.Any(e => e.OrgId == r.OrgId && e.EntityId == r.Id
                    && e.EventType == DomainEventType.CleaningCompletionReminder && e.OccurredAt >= r.ScheduledEndUtc),
            })
            .Take(ServiceRequestReminderService.MaxPerRun).ToListAsync(ct);
        foreach (var job in due)
        {
            var type = job.Reminded ? DomainEventType.CleaningCompletionEscalation : DomainEventType.CleaningCompletionReminder;
            DomainEventRecorder.Add(db, job.OrgId, type, job.Id, new { job.End, job.BookingId, job.PropertyId }, now,
                $"cleaning:{job.Id:N}:{job.End.Ticks}:{(int)type}");
        }
        if (due.Count > 0)
            await db.SaveChangesAsync(ct);
    }

    public async Task HandleAsync(DomainEvent domainEvent, CancellationToken ct)
    {
        if (domainEvent.Type is not (DomainEventType.CleaningCompletionReminder or DomainEventType.CleaningCompletionEscalation)
            || !flags.IsEnabled(FeatureFlags.Routines))
            return;

        var request = await Open(db).Include(r => r.Property)
            .FirstOrDefaultAsync(r => r.Id == domainEvent.EntityId && r.OrgId == domainEvent.OrgId
                && r.ScheduledEndUtc <= domainEvent.OccurredAt, ct);
        if (request != null)
            await notifier.NotifyOpenCleaningAsync(request, domainEvent.Type == DomainEventType.CleaningCompletionEscalation, ct);
    }
}
