using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentTokenLedger(AppDbContext db, TimeProvider clock) : IAgentTokenLedger
{
    public async Task RecordAsync(Guid orgId, string purpose, long tokens, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        if (tokens <= 0)
            return;

        // By the day of Rome, as the limits of a day are: the month is the sum of its days.
        var period = clock.TodayInRomeAsDateOnly();
        var id = Guid.NewGuid();
        // One statement: two runs of the same organization that end together add up instead of overwriting each other.
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO "AgentTokenUsages" ("Id", "OrgId", "Period", "Purpose", "Tokens")
             VALUES ({id}, {orgId}, {period}, {purpose}, {tokens})
             ON CONFLICT ("OrgId", "Period", "Purpose") DO UPDATE SET "Tokens" = "AgentTokenUsages"."Tokens" + EXCLUDED."Tokens"
             """,
            ct);
    }

    // The rows written when the ledger was kept by the month are on the first day of their month, so they still count in it.
    internal static async Task<IReadOnlyDictionary<string, long>> OfMonthAsync(AppDbContext db, Guid orgId, DateOnly month, CancellationToken ct)
    {
        var next = month.AddMonths(1);
        return await db.AgentTokenUsages.AsNoTracking()
            .Where(usage => usage.OrgId == orgId && usage.Period >= month && usage.Period < next)
            .GroupBy(usage => usage.Purpose)
            .Select(same => new { Purpose = same.Key, Tokens = same.Sum(usage => usage.Tokens) })
            .ToDictionaryAsync(same => same.Purpose, same => same.Tokens, ct);
    }

    /// <summary>What a purpose cost from one day to another, both included. It is read by the jobs too, which have no organization of their own.</summary>
    internal static Task<long> SpentAsync(AppDbContext db, Guid orgId, string purpose, DateOnly from, DateOnly to, CancellationToken ct) =>
        db.AgentTokenUsages.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(usage => usage.OrgId == orgId && usage.Purpose == purpose && usage.Period >= from && usage.Period <= to)
            .SumAsync(usage => usage.Tokens, ct);
}
