using System.Text.Json;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

internal sealed record AddonPurchaseIntent(
    Guid Id, Guid OrgId, string SubscriptionId, string Code, StripeAddonSnapshot Before,
    Dictionary<string, long> Quantities, string TargetFingerprint, DateTime ProrationDate, bool Compensating)
{
    internal bool MatchesBefore(StripeAddonSnapshot actual) =>
        SameAccount(actual) && actual.Fingerprint == Before.Fingerprint && actual.PurchaseId == Before.PurchaseId &&
        actual.Items.OrderBy(i => i.Id, StringComparer.Ordinal).SequenceEqual(Before.Items.OrderBy(i => i.Id, StringComparer.Ordinal));

    internal bool MatchesApplied(StripeAddonSnapshot actual)
    {
        if (!SameAccount(actual) || actual.Fingerprint != TargetFingerprint || actual.PurchaseId != Id.ToString("N"))
            return false;
        if (actual.Items.GroupBy(i => i.PriceId).Any(g => g.Count() > 1))
            return false;
        var unchanged = Before.Items.Where(i => !Quantities.ContainsKey(i.PriceId)).OrderBy(i => i.Id, StringComparer.Ordinal);
        if (!unchanged.SequenceEqual(actual.Items.Where(i => !Quantities.ContainsKey(i.PriceId)).OrderBy(i => i.Id, StringComparer.Ordinal)))
            return false;
        return Quantities.All(pair =>
        {
            var item = actual.Items.SingleOrDefault(i => i.PriceId == pair.Key);
            var prior = Before.Items.SingleOrDefault(i => i.PriceId == pair.Key);
            return item is not null && item.Quantity == pair.Value && (prior is null || item.Id == prior.Id);
        });
    }

    private bool SameAccount(StripeAddonSnapshot actual) =>
        Before.CustomerId == actual.CustomerId && Before.Status == actual.Status;
}

internal static class AddonPurchaseJournal
{
    internal static async Task<AddonPurchaseIntent?> LoadAsync(AppDbContext db, Guid orgId, CancellationToken ct)
    {
        if (!PostgresAdvisoryLocks.IsSupported(db)) return null;
        var json = await db.Database.SqlQuery<string>($"""
            SELECT "Intent" AS "Value" FROM "AddonPurchaseJournal" WHERE "OrgId" = {orgId} AND "Restored" = false
            """).SingleOrDefaultAsync(ct);
        return json is null ? null : JsonSerializer.Deserialize<AddonPurchaseIntent>(json)
            ?? throw new InvalidOperationException("Invalid add-on purchase journal.");
    }

    internal static async Task<List<Guid>> ListAsync(AppDbContext db, CancellationToken ct) =>
        PostgresAdvisoryLocks.IsSupported(db)
            ? await db.Database.SqlQuery<Guid>($"""
                SELECT "OrgId" AS "Value" FROM "AddonPurchaseJournal" WHERE "Restored" = false ORDER BY "CreatedAt"
                """).ToListAsync(ct)
            : [];

    internal static async Task InsertAsync(AppDbContext db, AddonPurchaseIntent intent, CancellationToken ct)
    {
        if (!PostgresAdvisoryLocks.IsSupported(db)) return;
        var json = JsonSerializer.Serialize(intent);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AddonPurchaseJournal" ("Id", "OrgId", "Intent", "CreatedAt", "Restored")
            VALUES ({intent.Id}, {intent.OrgId}, {json}, {intent.ProrationDate}, false)
            """, ct);
    }

    internal static async Task DeleteAsync(AppDbContext db, AddonPurchaseIntent intent, CancellationToken ct)
    {
        if (!PostgresAdvisoryLocks.IsSupported(db)) return;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM "AddonPurchaseJournal" WHERE "Id" = {intent.Id} AND "OrgId" = {intent.OrgId}
            """, ct);
    }

    internal static async Task MarkCompensatingAsync(AppDbContext db, AddonPurchaseIntent intent, CancellationToken ct)
    {
        if (!PostgresAdvisoryLocks.IsSupported(db)) return;
        var json = JsonSerializer.Serialize(intent with { Compensating = true });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "AddonPurchaseJournal" SET "Intent" = {json} WHERE "Id" = {intent.Id} AND "OrgId" = {intent.OrgId}
            """, ct);
    }

    internal static async Task MarkRestoredAsync(AppDbContext db, AddonPurchaseIntent intent, CancellationToken ct)
    {
        if (!PostgresAdvisoryLocks.IsSupported(db)) return;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "AddonPurchaseJournal" SET "Restored" = true WHERE "Id" = {intent.Id} AND "OrgId" = {intent.OrgId}
            """, ct);
    }
}
