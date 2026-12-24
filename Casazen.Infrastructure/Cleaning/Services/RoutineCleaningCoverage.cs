using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Core.Routines.Services;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Cleaning.Services;

public sealed record RoutineCleaningStay(
    Guid BookingId,
    Guid PropertyId,
    BookingSource Source,
    DateTime CheckInDate,
    DateTime CheckOutDate,
    int Guests,
    DateTime BookedAt,
    StayTriggerClock Clock)
{
    public RoutineConditionFacts Facts => RoutineConditionFacts.OfBooking(PropertyId, Source, CheckInDate, CheckOutDate, Guests, BookedAt);
}

// The stays whose cleaning a routine will still create: the routine runs CreateCleaningRequest, its condition holds for the stay, the property has a
// cleaner set up (without one the action creates nothing) and its trigger has not passed, or the routine is paused on a wait. A trigger that passed without
// a cleaning is the host's again, and so is a stay whose supplier refused or whose automation already failed.
internal static class RoutineCleaningCoverage
{
    public static async Task<IReadOnlySet<Guid>> CoveredAsync(
        AppDbContext db, IConditionEvaluator conditions, Guid orgId, IReadOnlyCollection<RoutineCleaningStay> stays, DateTime nowUtc, CancellationToken ct)
    {
        var covered = new HashSet<Guid>();
        if (stays.Count == 0)
            return covered;

        var routines = (await db.Routines.AsNoTracking()
                .Where(r => r.OrgId == orgId && r.Active && !r.TestMode)
                .Select(r => new { r.Id, r.EventType, r.EventConfig, r.ConditionJson, r.ActionsJson })
                .ToListAsync(ct))
            .Where(r => RoutineAction.TryParseList(r.ActionsJson, out var actions) && actions.Any(a => a.Type == RoutineActionType.CreateCleaningRequest))
            .ToList();
        if (routines.Count == 0)
            return covered;

        var propertyIds = stays.Select(s => s.PropertyId).Distinct().ToList();
        var setUp = (await db.PropertyCleaningSetups.AsNoTracking()
                .Where(s => s.OrgId == orgId && s.Active && propertyIds.Contains(s.PropertyId))
                .Select(s => s.PropertyId)
                .ToListAsync(ct))
            .ToHashSet();

        var bookingIds = stays.Select(s => s.BookingId).ToList();
        var raised = nameof(ActivityType.CleaningDue);
        var gaveUp = (await db.ServiceRequests.AsNoTracking()
                .Where(r => r.OrgId == orgId && r.BookingId != null && bookingIds.Contains(r.BookingId.Value)
                    && r.Category == ServiceCategories.Cleaning && r.Status == ServiceRequestStatus.Rifiutato)
                .Select(r => r.BookingId!.Value)
                .ToListAsync(ct))
            .Concat(await db.InternalActivities.AsNoTracking()
                .Where(a => a.OrgId == orgId && a.ActivityType == raised && a.EntityId != null && bookingIds.Contains(a.EntityId.Value))
                .Select(a => a.EntityId!.Value)
                .ToListAsync(ct))
            .ToHashSet();

        var routineIds = routines.Select(r => r.Id).ToList();
        var paused = (await db.RoutineExecutions.AsNoTracking()
                .Where(e => e.OrgId == orgId && routineIds.Contains(e.RoutineId) && e.Outcome == RoutineExecutionOutcomes.Waiting)
                .Select(e => e.ResultJson)
                .ToListAsync(ct))
            .Select(json => RoutinePayload.TryGetId(RoutinePayload.FromJson(RoutineExecutionResult.Parse(json).PayloadJson), "bookingId", out var id) ? id : Guid.Empty)
            .ToHashSet();

        foreach (var stay in stays.Where(s => setUp.Contains(s.PropertyId) && !gaveUp.Contains(s.BookingId)))
        {
            if (paused.Contains(stay.BookingId))
            {
                covered.Add(stay.BookingId);
                continue;
            }

            var facts = stay.Facts;
            foreach (var routine in routines)
            {
                if (!RoutineStayTiming.StillToRun(routine.EventType, TimeTrigger.OffsetHours(routine.EventConfig), stay.Clock, nowUtc))
                    continue;
                if (await ScheduledMessageConditions.HoldsAsync(conditions, orgId, routine.Id, routine.ConditionJson, facts, null, ct))
                {
                    covered.Add(stay.BookingId);
                    break;
                }
            }
        }

        return covered;
    }

    // The stays a routine was meant for and left without a cleaning: its moment passed (the stay was booked before the routine, nobody recorded the arrival,
    // the run did not go through) and no other routine will take it. A stay the routine turned down stays with the host. Runs outside a tenant scope too.
    public static async Task<IReadOnlySet<Guid>> MissedAsync(
        AppDbContext db, IConditionEvaluator conditions, Guid orgId, IReadOnlyCollection<RoutineCleaningStay> stays, DateTime nowUtc, CancellationToken ct)
    {
        var missed = new HashSet<Guid>();
        string[] tenant = [AppDbContext.TenantQueryFilter];
        var routines = (await db.Routines.IgnoreQueryFilters(tenant).AsNoTracking()
                .Where(r => r.OrgId == orgId && r.Active && !r.TestMode)
                .Select(r => new { r.Id, r.EventType, r.EventConfig, r.ConditionJson, r.ActionsJson })
                .ToListAsync(ct))
            .Where(r => RoutineAction.TryParseList(r.ActionsJson, out var actions) && actions.Any(a => a.Type == RoutineActionType.CreateCleaningRequest))
            .ToList();
        if (stays.Count == 0 || routines.Count == 0)
            return missed;

        var bookingIds = stays.Select(s => s.BookingId).ToList();
        var routineIds = routines.Select(r => r.Id).ToList();
        var bookingOfEvent = (await db.OutboxEvents.IgnoreQueryFilters(tenant).AsNoTracking()
                .Where(e => e.OrgId == orgId && bookingIds.Contains(e.EntityId))
                .Select(e => new { e.Id, e.EntityId, e.EventType, e.OccurredAt })
                .ToListAsync(ct))
            .ToDictionary(e => e.Id.ToString("D"));
        var eventIds = bookingOfEvent.Keys.ToList();
        var decided = (await db.RoutineExecutions.IgnoreQueryFilters(tenant).AsNoTracking()
                .Where(e => e.OrgId == orgId && routineIds.Contains(e.RoutineId) && eventIds.Contains(e.EventId))
                .Select(e => new { e.EventId, e.Outcome, e.ResultJson })
                .ToListAsync(ct))
            .Where(e => e.Outcome is RoutineExecutionOutcomes.Pending or RoutineExecutionOutcomes.Running or RoutineExecutionOutcomes.Waiting
                || RoutineExecutionResult.Parse(e.ResultJson).Actions.Any(a => a.Type == RoutineActionType.CreateCleaningRequest
                    && a.Code is (RoutineCodes.AiConditionFalse or RoutineCodes.AiNotSelected)))
            .Select(e => bookingOfEvent[e.EventId].EntityId)
            .Concat(bookingOfEvent.Values
                .Where(e => e.EventType == DomainEventType.BookingConfirmed && nowUtc < e.OccurredAt + RoutineStayTiming.RunLag)
                .Select(e => e.EntityId))
            .ToHashSet();

        foreach (var stay in stays.Where(s => !decided.Contains(s.BookingId)))
        {
            var meant = false;
            var ahead = false;
            foreach (var routine in routines)
            {
                if (!await ScheduledMessageConditions.HoldsAsync(conditions, orgId, routine.Id, routine.ConditionJson, stay.Facts, null, ct))
                    continue;
                meant |= RoutineStayTiming.ComesForEveryStay(routine.EventType);
                ahead |= RoutineStayTiming.StillToRun(routine.EventType, TimeTrigger.OffsetHours(routine.EventConfig), stay.Clock, nowUtc);
            }

            if (meant && !ahead)
                missed.Add(stay.BookingId);
        }

        return missed;
    }
}
