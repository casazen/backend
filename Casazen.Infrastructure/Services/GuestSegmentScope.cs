using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Models;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

// A group is an organization-wide definition with no property of its own, but its rules can name properties
// ("propertyHistory"). A collaborator who reaches only some properties sees a group only when every property it names
// is one of theirs: the name of a group and the ids in its rules would otherwise tell them about the other properties.
public static class GuestSegmentScope
{
    public static async Task<List<GuestSegment>> VisibleAsync(AppDbContext db, HostScope scope, CancellationToken ct, Guid? segmentId = null)
    {
        var segments = await db.GuestSegments.Where(s => s.OrgId == scope.OrgId && (segmentId == null || s.Id == segmentId))
            .OrderByDescending(s => s.CreatedAt).ToListAsync(ct);
        if (scope.IsOrgWide) return segments;
        var reachable = await ReachablePropertiesAsync(db, scope, ct);
        return segments.Where(s => ConditionOf(s) is { } condition && MarketingSegmentRules.NamesOnly(condition, reachable)).ToList();
    }

    public static async Task<GuestSegment?> FindAsync(AppDbContext db, HostScope scope, Guid segmentId, CancellationToken ct) =>
        (await VisibleAsync(db, scope, ct, segmentId)).SingleOrDefault();

    // An org-wide caller may keep naming a property that was deleted since: the rule then selects its past guests.
    public static async Task<bool> ReachesAsync(AppDbContext db, HostScope scope, Condition condition, CancellationToken ct) =>
        scope.IsOrgWide || MarketingSegmentRules.PropertyReferences(condition).Count == 0 ||
        MarketingSegmentRules.NamesOnly(condition, await ReachablePropertiesAsync(db, scope, ct));

    public static Condition? ConditionOf(GuestSegment segment)
    {
        try { return JsonSerializer.Deserialize<Condition>(segment.ConditionJson); }
        catch (JsonException) { return null; }
    }

    public static async Task<HashSet<Guid>> ReachablePropertiesAsync(AppDbContext db, HostScope scope, CancellationToken ct) =>
        (await db.Properties.Where(p => p.OrgId == scope.OrgId).InScope(scope).Select(p => p.Id).ToListAsync(ct)).ToHashSet();
}
