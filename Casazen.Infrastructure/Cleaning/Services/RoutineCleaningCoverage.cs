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
    StayTriggerClock Clock);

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

            var facts = RoutineConditionFacts.OfBooking(stay.PropertyId, stay.Source, stay.CheckInDate, stay.CheckOutDate, stay.Guests, stay.BookedAt);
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
}
