using Casazen.Core.Entities.Enums;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Owners.Services;

// The accounting reach of an owner-portal caller, one entry per org and owner profile: each is read in a scope of its own, as that org (ADR-011).
internal sealed record OwnerPortalReach(Guid OrgId, Guid OwnerId, IReadOnlyCollection<Guid> PropertyIds, IReadOnlyCollection<Guid> StayPropertyIds)
{
    public static IReadOnlyList<OwnerPortalReach> Of(OwnerPortalAccess access, Guid? propertyId) =>
        access.With(OwnerPortalPermission.AccountingRead)
            .Where(g => propertyId is null || g.PropertyId == propertyId)
            .GroupBy(g => (g.OrgId, g.PropertyOwnerId))
            .Select(g => new OwnerPortalReach(
                g.Key.OrgId,
                g.Key.PropertyOwnerId,
                g.Select(x => x.PropertyId).Distinct().ToList(),
                // The own stays follow the rule of the stays list: a calendar or a stay permission on the property, not the accounting one alone.
                access.Grants
                    .Where(x => x.OrgId == g.Key.OrgId && x.PropertyOwnerId == g.Key.PropertyOwnerId
                                && g.Any(a => a.PropertyId == x.PropertyId)
                                && (x.Permissions.HasFlag(OwnerPortalPermission.CalendarRead) || x.Permissions.HasFlag(OwnerPortalPermission.StaysRequest)))
                    .Select(x => x.PropertyId)
                    .Distinct()
                    .ToList()))
            .ToList();

    // Approved stays of this owner profile that touch [from, to], a departure on from included; dates only.
    public async Task<IReadOnlyList<OwnerPortalOwnStay>> OwnStaysAsync(AppDbContext db, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (StayPropertyIds.Count == 0)
            return [];

        var ids = StayPropertyIds.ToList();
        var end = to.AddDays(1);
        var stays = await db.OwnerStayRequests.AsNoTracking()
            .Where(s => s.OrgId == OrgId && s.PropertyOwnerId == OwnerId && ids.Contains(s.PropertyId)
                        && s.Status == OwnerStayStatus.Approved && s.StartDate < end && s.EndDate >= from)
            .Join(db.Properties.Where(p => p.OrgId == OrgId), s => s.PropertyId, p => p.Id,
                (s, p) => new { s.Id, s.PropertyId, s.StartDate, s.EndDate, p.Name, p.ShortCode })
            .ToListAsync(ct);
        return stays
            .Select(s => new OwnerPortalOwnStay(
                s.Id, s.PropertyId, s.Name, s.ShortCode, s.StartDate, s.EndDate,
                s.EndDate.DayNumber - s.StartDate.DayNumber, OwnerBookingNetRules.NightsWithin(s.StartDate, s.EndDate, from, to)))
            .OrderBy(s => s.Arrival)
            .ThenBy(s => s.StayId)
            .ToList();
    }
}
