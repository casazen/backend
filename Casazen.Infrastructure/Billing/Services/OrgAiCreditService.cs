using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Services;

public sealed class OrgAiCreditService(AppDbContext db, IConfiguration configuration, TimeProvider clock) : IOrgAiCredit
{
    public const long DefaultMonthlyTokens = 2_000_000;
    public const long DefaultTopUpTokens = 1_000_000;

    public static long MonthlyTokens(IConfiguration configuration) =>
        configuration.GetValue<long?>("Billing:AiCredit:MonthlyTokens") is long v and > 0 ? v : DefaultMonthlyTokens;

    public static long TopUpTokens(IConfiguration configuration) =>
        configuration.GetValue<long?>("Billing:AiCredit:TopUpTokens") is long v and > 0 ? v : DefaultTopUpTokens;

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
        var included = MonthlyTokens(configuration);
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

    private Task EnsureAsync(Guid orgId, DateOnly period, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "OrgAiCredits" ("OrgId", "Period", "IncludedTokens", "TopUpTokens", "UsedTokens", "UpdatedAt")
            VALUES ({orgId}, {period}, {MonthlyTokens(configuration)}, 0, 0, now())
            ON CONFLICT ("OrgId", "Period") DO NOTHING
            """, cancellationToken);
}
