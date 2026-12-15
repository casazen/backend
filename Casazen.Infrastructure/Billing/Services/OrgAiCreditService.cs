using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Services;

public sealed class OrgAiCreditService(AppDbContext db, IConfiguration configuration, TimeProvider clock) : IOrgAiCredit
{
    public const long DefaultMonthlyTokens = 2_000_000;
    public const long DefaultTopUpTokens = 1_000_000;
    public static long BaseTopUpCents => (long)(100 * Base31Offer.Monthly("ai-topup"));

    public static string? BaseTopUpPrice(IConfiguration configuration) => Base31Offer.TopUpPrice(configuration, "ai-topup");

    public static long MonthlyTokens(IConfiguration configuration) =>
        configuration.GetValue<long?>("Billing:AiCredit:MonthlyTokens") is long v and > 0 ? v : DefaultMonthlyTokens;

    public static long TopUpTokens(IConfiguration configuration, int catalog = CommercialCatalogs.Legacy) =>
        catalog < CommercialCatalogs.Base31 && configuration.GetValue<long?>("Billing:AiCredit:TopUpTokens") is long v and > 0 ? v : DefaultTopUpTokens;

    private async Task<long> IncludedAsync(Guid orgId, CancellationToken ct)
    {
        var configured = MonthlyTokens(configuration);
        if (configured == DefaultMonthlyTokens) return configured;
        var fixedCredit = await db.Orgs.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(o => o.Id == orgId && o.CommercialCatalog >= CommercialCatalogs.Base31, ct);
        return fixedCredit ? DefaultMonthlyTokens : configured;
    }

    public DateOnly CurrentPeriod()
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return new DateOnly(now.Year, now.Month, 1);
    }

    public async Task<AiCreditStatus> GetAsync(Guid orgId, CancellationToken cancellationToken = default)
    {
        var period = CurrentPeriod();
        await EnsureAsync(orgId, period, cancellationToken);
        return await db.Database.SqlQuery<AiCreditStatus>($"""
            SELECT "Period", "IncludedTokens", "TopUpTokens", "UsedTokens" FROM "OrgAiCredits" WHERE "OrgId" = {orgId} AND "Period" = {period}
            """).SingleAsync(cancellationToken);
    }

    public async Task<bool> TryReserveAsync(Guid orgId, DateOnly period, long tokens, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tokens);
        await EnsureAsync(orgId, period, cancellationToken);
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "OrgAiCredits" SET "UsedTokens" = "UsedTokens" + {tokens}, "UpdatedAt" = now()
            WHERE "OrgId" = {orgId} AND "Period" = {period} AND "UsedTokens" + {tokens} <= "IncludedTokens" + "TopUpTokens"
            """, cancellationToken) == 1;
    }

    public Task SettleAsync(Guid orgId, DateOnly period, long delta, CancellationToken cancellationToken = default) =>
        delta == 0 ? Task.CompletedTask : db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "OrgAiCredits" SET "UsedTokens" = GREATEST(0, "UsedTokens" + {delta}), "UpdatedAt" = now()
            WHERE "OrgId" = {orgId} AND "Period" = {period}
            """, cancellationToken);

    public async Task<bool> AddTopUpAsync(Guid orgId, string checkoutSessionId, long tokens, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkoutSessionId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tokens);
        var period = CurrentPeriod();
        var included = await IncludedAsync(orgId, cancellationToken);
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH topup AS (
                INSERT INTO "OrgAiCreditTopUps" ("CheckoutSessionId", "OrgId", "Period", "Tokens", "CreatedAt")
                VALUES ({checkoutSessionId}, {orgId}, {period}, {tokens}, now())
                ON CONFLICT ("CheckoutSessionId") DO NOTHING
                RETURNING "Tokens")
            INSERT INTO "OrgAiCredits" ("OrgId", "Period", "IncludedTokens", "TopUpTokens", "UsedTokens", "UpdatedAt")
            SELECT {orgId}, {period}, {included}, "Tokens", 0, now() FROM topup
            ON CONFLICT ("OrgId", "Period") DO UPDATE SET "TopUpTokens" = "OrgAiCredits"."TopUpTokens" + EXCLUDED."TopUpTokens", "UpdatedAt" = now()
            """, cancellationToken) == 1;
    }

    private async Task EnsureAsync(Guid orgId, DateOnly period, CancellationToken cancellationToken)
    {
        var included = await IncludedAsync(orgId, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "OrgAiCredits" ("OrgId", "Period", "IncludedTokens", "TopUpTokens", "UsedTokens", "UpdatedAt")
            VALUES ({orgId}, {period}, {included}, 0, 0, now())
            ON CONFLICT ("OrgId", "Period") DO NOTHING
            """, cancellationToken);
    }
}
