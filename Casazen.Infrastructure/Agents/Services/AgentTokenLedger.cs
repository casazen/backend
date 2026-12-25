using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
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

        var period = PeriodOf(clock.GetUtcNow());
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

    public static DateOnly PeriodOf(DateTimeOffset now) => new(now.UtcDateTime.Year, now.UtcDateTime.Month, 1);

    internal static async Task<IReadOnlyDictionary<string, long>> OfMonthAsync(AppDbContext db, Guid orgId, DateOnly period, CancellationToken ct) =>
        await db.AgentTokenUsages.AsNoTracking()
            .Where(usage => usage.OrgId == orgId && usage.Period == period)
            .ToDictionaryAsync(usage => usage.Purpose, usage => usage.Tokens, ct);
}
