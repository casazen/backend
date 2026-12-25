using Casazen.Core.Agents;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Regulatory;
using Casazen.Core.Routines.Services;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services.Builtins;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Cleaning.Services;

public sealed record UsualCleaningStay(Guid OrgId, Guid BookingId);

/// <summary>
/// The stays whose cleaning goes to the usual cleaner of the property without anyone asking (<c>Features:HostTaskAutomation</c>): the host chose the
/// supplier, the price and the time once. An organization with a cleaning routine, also a paused one, decides with that routine: only the stays an
/// active routine was meant for and missed (<see cref="RoutineCleaningCoverage.MissedAsync"/>) are taken here;
/// with <see cref="FeatureFlags.DashboardTodayCards"/> a routine in test mode sends nothing, so it decides nothing.
/// </summary>
public sealed class UsualCleaningPlanner(AppDbContext db, IFeatureFlags flags, TimeProvider clock, IConditionEvaluator? conditions = null)
{
    public const int DaysBeforeDeparture = 7;

    public bool Enabled => flags.IsEnabled(FeatureFlags.HostTaskAutomation) && flags.IsEnabled(FeatureFlags.Routines);

    public async Task<IReadOnlyList<UsualCleaningStay>> DueAsync(CancellationToken ct)
    {
        if (!Enabled)
            return [];

        var today = clock.TodayInRome();
        var until = today.AddDays(DaysBeforeDeparture);
        var stays = await Automatic(db.Bookings.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking())
            .Where(b => b.CheckOutDate >= today && b.CheckOutDate <= until)
            .OrderBy(b => b.CheckOutDate)
            .Select(b => new UsualCleaningStay(b.OrgId, b.Id))
            .ToListAsync(ct);
        var decidedByRoutine = await OrgsWithCleaningRoutineAsync(stays.Select(s => s.OrgId).Distinct().ToList(), ct);
        var missed = new HashSet<Guid>();
        foreach (var org in stays.Where(s => decidedByRoutine.Contains(s.OrgId)).GroupBy(s => s.OrgId))
            missed.UnionWith(await MissedByRoutineAsync(org.Key, org.Select(s => s.BookingId).ToList(), ct));

        return stays.Where(s => !decidedByRoutine.Contains(s.OrgId) || missed.Contains(s.BookingId)).ToList();
    }

    /// <summary>The stays of <paramref name="bookingIds"/> CasaZen will still send to the usual cleaner: nothing is missing for them yet.</summary>
    public async Task<IReadOnlySet<Guid>> CoveredAsync(Guid orgId, IReadOnlyCollection<Guid> bookingIds, CancellationToken ct)
    {
        if (!Enabled || bookingIds.Count == 0)
            return new HashSet<Guid>();

        var today = clock.TodayInRome();
        var automatic = (await Automatic(db.Bookings.AsNoTracking().Where(b => b.OrgId == orgId && bookingIds.Contains(b.Id)))
                .Where(b => b.CheckOutDate >= today)
                .Select(b => b.Id)
                .ToListAsync(ct))
            .ToHashSet();
        return automatic.Count > 0 && (await OrgsWithCleaningRoutineAsync([orgId], ct)).Count > 0
            ? await MissedByRoutineAsync(orgId, automatic, ct)
            : automatic;
    }

    private async Task<IReadOnlySet<Guid>> MissedByRoutineAsync(Guid orgId, IReadOnlyCollection<Guid> bookingIds, CancellationToken ct)
    {
        if (conditions is null)
            return new HashSet<Guid>();

        var stays = (await db.Bookings.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
                .Where(b => b.OrgId == orgId && bookingIds.Contains(b.Id))
                .Select(b => new
                {
                    b.Id,
                    b.PropertyId,
                    b.Source,
                    b.CheckInDate,
                    b.CheckOutDate,
                    b.NumberOfGuests,
                    b.CreatedAt,
                    b.Status,
                    b.ArrivedAt,
                    b.Property.Timezone,
                    b.Property.CheckInFrom,
                    b.Property.CheckOutBy,
                })
                .ToListAsync(ct))
            .Select(b => new RoutineCleaningStay(
                b.Id, b.PropertyId, b.Source, b.CheckInDate, b.CheckOutDate, b.NumberOfGuests, b.CreatedAt,
                new StayTriggerClock(
                    DateOnly.FromDateTime(b.CheckInDate), DateOnly.FromDateTime(b.CheckOutDate), b.CheckInFrom, b.CheckOutBy, RomeCalendar.ZoneOf(b.Timezone),
                    b.Status == BookingStatus.CheckedIn || b.ArrivedAt is not null, false, b.ArrivedAt, b.CreatedAt)))
            .ToList();
        return await RoutineCleaningCoverage.MissedAsync(db, conditions, orgId, stays, clock.GetUtcNow().UtcDateTime, ct);
    }

    // Any earlier request counts, a cancelled or refused one too: the host dealt with that cleaning. A «To do» already raised says the automation failed.
    private IQueryable<Booking> Automatic(IQueryable<Booking> stays)
    {
        var setups = db.PropertyCleaningSetups.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
        var requests = db.ServiceRequests.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
        var cleanings = db.StayCleanings.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
        var activities = db.InternalActivities.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
        var raised = nameof(ActivityType.CleaningDue);
        if (AgentBuiltinSwitch.OffIn(db, flags, AgentBuiltinKeys.UsualCleaning) is { } off)
            stays = stays.Where(b => !off.Contains(b.OrgId));

        return stays
            .Where(b => AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.Status != BookingStatus.CheckedOut && b.NoShowAt == null)
            .Where(b => setups.Any(s => s.OrgId == b.OrgId && s.PropertyId == b.PropertyId && s.Active))
            .Where(b => !cleanings.Any(c => c.OrgId == b.OrgId && c.BookingId == b.Id))
            .Where(b => !requests.Any(r => r.OrgId == b.OrgId && r.BookingId == b.Id && r.Category == ServiceCategories.Cleaning))
            .Where(b => !activities.Any(a => a.OrgId == b.OrgId
                && ((a.BookingId == b.Id && a.Action == null && a.ActivityType == InternalActivity.CleaningActivityType && a.StaffUserId != null)
                    || (a.EntityId == b.Id && a.ActivityType == raised))));
    }

    private async Task<IReadOnlySet<Guid>> OrgsWithCleaningRoutineAsync(IReadOnlyCollection<Guid> orgIds, CancellationToken ct)
    {
        if (orgIds.Count == 0)
            return new HashSet<Guid>();

        var trialsDecide = !flags.IsEnabled(FeatureFlags.DashboardTodayCards);
        return (await db.Routines.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
                .Where(r => orgIds.Contains(r.OrgId) && (trialsDecide || !r.TestMode))
                .Select(r => new { r.OrgId, r.ActionsJson })
                .ToListAsync(ct))
            .Where(r => RoutineAction.TryParseList(r.ActionsJson, out var actions) && actions.Any(a => a.Type == RoutineActionType.CreateCleaningRequest))
            .Select(r => r.OrgId)
            .ToHashSet();
    }
}
