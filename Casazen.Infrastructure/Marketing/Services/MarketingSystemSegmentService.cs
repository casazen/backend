using System.Text.Json.Nodes;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Marketing;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// Keeps the rows of the system groups of an org equal to <see cref="MarketingSystemSegments"/>: one per key, the rules from the code, the name in
/// the org's language. It runs when the groups are read, so only the rows that changed are written, and each write is an upsert on the unique
/// index of the key: two tabs that open the page together both succeed. The group of a property that is no longer an active short-term home
/// goes away when nothing uses it and is only hidden otherwise, because deleting a group deletes its campaigns.
/// </summary>
public sealed class MarketingSystemSegmentService(
    AppDbContext db,
    IMarketingSegmentNames names,
    TimeProvider timeProvider,
    ILogger<MarketingSystemSegmentService> logger)
{
    public async Task<IReadOnlySet<string>> EnsureAsync(Guid orgId, CancellationToken ct)
    {
        var language = await db.Orgs.AsNoTracking().Where(o => o.Id == orgId).Select(o => o.DefaultLanguage).SingleOrDefaultAsync(ct) ?? "it";
        var properties = await db.Properties.AsNoTracking()
            .Where(p => p.OrgId == orgId && !p.IsDeleted && p.IsActive && p.RentalMode == RentalMode.Short)
            .OrderBy(p => p.Name).Select(p => new { p.Id, p.Name }).ToListAsync(ct);
        var wanted = MarketingSystemSegments.For(properties.Select(p => p.Id))
            .Select(segment => (Segment: segment, Name: Fit(names.Name(segment.Key, properties.FirstOrDefault(p => p.Id == segment.PropertyId)?.Name, language))))
            .ToList();
        var existing = await db.GuestSegments.AsNoTracking().Where(s => s.OrgId == orgId && s.SystemKey != null)
            .Select(s => new { s.Id, s.SystemKey, s.Name, s.ConditionJson }).ToListAsync(ct);

        var written = 0;
        foreach (var (segment, name) in wanted)
        {
            var row = existing.FirstOrDefault(e => e.SystemKey == segment.Key);
            if (row is not null && row.Name == name && SameJson(row.ConditionJson, segment.ConditionJson))
                continue;
            await UpsertAsync(orgId, segment, name, ct);
            written++;
        }

        var keys = wanted.Select(item => item.Segment.Key).ToHashSet(StringComparer.Ordinal);
        var stale = existing.Where(e => !keys.Contains(e.SystemKey!)).Select(e => e.Id).ToList();
        var removed = stale.Count == 0 ? 0 : await RemoveUnusedAsync(orgId, stale, ct);
        if (written > 0 || removed > 0)
            logger.LogInformation("System groups of org {OrgId}: {Written} written, {Removed} removed", orgId, written, removed);
        return keys;
    }

    private async Task UpsertAsync(Guid orgId, MarketingSystemSegment segment, string name, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var json = segment.ConditionJson;
        if (db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "GuestSegments" ("Id", "OrgId", "Name", "ConditionJson", "SystemKey", "CreatedAt")
                VALUES ({Guid.NewGuid()}, {orgId}, {name}, CAST({json} AS jsonb), {segment.Key}, {now})
                ON CONFLICT ("OrgId", "SystemKey") WHERE "SystemKey" IS NOT NULL
                DO UPDATE SET "Name" = EXCLUDED."Name", "ConditionJson" = EXCLUDED."ConditionJson"
                """, ct);
            return;
        }

        var row = await db.GuestSegments.SingleOrDefaultAsync(s => s.OrgId == orgId && s.SystemKey == segment.Key, ct);
        if (row is null)
            db.GuestSegments.Add(row = new GuestSegment { OrgId = orgId, SystemKey = segment.Key, CreatedAt = now });
        row.Name = name;
        row.ConditionJson = json;
        await db.SaveChangesAsync(ct);
    }

    private async Task<int> RemoveUnusedAsync(Guid orgId, List<Guid> stale, CancellationToken ct)
    {
        var newsletter = await db.MarketingStudioSettings.AsNoTracking().Where(s => s.OrgId == orgId).Select(s => s.NewsletterJson).SingleOrDefaultAsync(ct);
        var unused = await db.GuestSegments
            .Where(s => s.OrgId == orgId && stale.Contains(s.Id)
                && !db.Campaigns.Any(c => c.OrgId == orgId && c.SegmentId == s.Id)
                && !db.MarketingAssets.Any(a => a.OrgId == orgId && a.SegmentId == s.Id))
            .ToListAsync(ct);
        unused.RemoveAll(s => newsletter?.Contains(s.Id.ToString("D"), StringComparison.OrdinalIgnoreCase) == true);
        if (unused.Count == 0) return 0;
        db.GuestSegments.RemoveRange(unused);
        await db.SaveChangesAsync(ct);
        return unused.Count;
    }

    // PostgreSQL gives jsonb back with its own spacing and key order.
    private static bool SameJson(string stored, string wanted)
    {
        try
        {
            return JsonNode.DeepEquals(JsonNode.Parse(stored), JsonNode.Parse(wanted));
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static string Fit(string name) => name.Length <= GuestSegment.NameMaxLength ? name : name[..GuestSegment.NameMaxLength];
}
