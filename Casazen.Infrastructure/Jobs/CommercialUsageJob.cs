using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Jobs;

/// <summary>
/// The usage the add-ons of the offer of 2026-12 bill on top of their monthly fee: the SDI sends beyond the ones included (DEC-GEN-91), reported to a Stripe meter,
/// and the per-property part of the channel manager (DEC-GEN-89), kept at the number of properties of the org.
/// </summary>
public sealed class CommercialUsageJob(
    AppDbContext db,
    IStripeBillingService stripe,
    IConfiguration configuration,
    IFeatureFlags featureFlags,
    TimeProvider clock,
    ILogger<CommercialUsageJob> logger,
    IOrgAddonService? addonPurchases = null)
{
    public sealed class SdiMonthRow
    {
        public Guid OrgId { get; init; }
        public DateOnly Period { get; init; }
        public int Sent { get; init; }
        public required string CustomerId { get; init; }
        public int? ReportedExcess { get; init; }
    }

    [DisableConcurrentExecution(300)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        List<Exception> failures = [];
        if (addonPurchases is not null)
            await addonPurchases.RecoverPendingPurchasesAsync(ct);
        await ReportSdiExcessAsync(failures, ct);
        await SyncChannelPropertiesAsync(failures, ct);
        if (failures.Count > 0) throw new AggregateException(failures);
    }

    public async Task ReportSdiExcessAsync(List<Exception> failures, CancellationToken ct)
    {
        var eventName = configuration["Billing:Sdi:ExcessMeterEvent"]?.Trim();
        if (!featureFlags.IsEnabled(FeatureFlags.SdiSendMetering) || string.IsNullOrEmpty(eventName))
            return;

        var now = clock.GetUtcNow().UtcDateTime;
        var current = SdiSendUsage.PeriodOf(now);
        var previous = current.AddMonths(-1);
        var included = SdiSendUsage.IncludedMonthlySends(configuration);
        var rows = await db.Database.SqlQuery<SdiMonthRow>($"""
            SELECT s."OrgId", s."Period", count(*)::integer AS "Sent", o."StripeCustomerId" AS "CustomerId", r."ReportedExcess"
            FROM "SdiSends" s
            JOIN "Orgs" o ON o."Id" = s."OrgId"
            LEFT JOIN "SdiExcessReports" r ON r."OrgId" = s."OrgId" AND r."Period" = s."Period"
            WHERE s."Period" IN ({current}, {previous}) AND o."StripeCustomerId" IS NOT NULL
            GROUP BY s."OrgId", s."Period", o."StripeCustomerId", r."ReportedExcess"
            """).ToListAsync(ct);

        foreach (var row in rows)
        {
            var excess = Math.Max(0, row.Sent - included);
            if (excess == (row.ReportedExcess ?? 0))
                continue;
            // The meter keeps the last value of the month, so a month already closed gets its final count stamped inside the month.
            var stamp = row.Period == current ? now : row.Period.AddMonths(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddTicks(-1);
            try
            {
                await stripe.ReportAgencyUnitsAsync(row.CustomerId, eventName, excess, stamp, ct);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "SdiExcessReports" ("OrgId", "Period", "ReportedExcess", "ReportedAt") VALUES ({row.OrgId}, {row.Period}, {excess}, {now})
                    ON CONFLICT ("OrgId", "Period") DO UPDATE SET "ReportedExcess" = EXCLUDED."ReportedExcess", "ReportedAt" = EXCLUDED."ReportedAt"
                    """, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Could not report the SDI sends beyond the add-on of org {OrgId} for {Period:yyyy-MM}", row.OrgId, row.Period);
                failures.Add(ex);
            }
        }
    }

    public async Task SyncChannelPropertiesAsync(List<Exception> failures, CancellationToken ct)
    {
        // The per-property line is separate from the monthly price. Once that price is gone the add-on is no longer paid,
        // and this job removes the line the subscription event did not already drop.
        const string channels = "\"" + CommercialAddon.Channels + "\"";
        var orgs = await db.Orgs.IgnoreQueryFilters().AsNoTracking()
            .Where(o => o.CommercialCatalog >= CommercialCatalogs.Addons2026 && !o.IsAgency && o.CommercialPaymentConfirmed &&
                        o.SubscriptionId != null &&
                        (o.SubscriptionStatus == SubscriptionStatus.Active || o.SubscriptionStatus == SubscriptionStatus.Trialing || o.SubscriptionStatus == SubscriptionStatus.PastDue) &&
                        ((o.CommercialPaidAddonsJson != null && o.CommercialPaidAddonsJson.Contains(channels)) ||
                         (o.CommercialSignupJson != null && o.CommercialSignupJson.Contains(channels))))
            .Select(o => new { o.Id, o.PlanTier, o.SubscriptionId, o.CommercialPaidAddonsJson })
            .ToListAsync(ct);

        foreach (var org in orgs)
        {
            try
            {
                await using var billingLock = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(
                    db, PostgresAdvisoryLocks.Scope.OrgBillingCheckout, org.Id.ToString("N"), ct);
                if (billingLock is null || await AddonPurchaseJournal.LoadAsync(db, org.Id, ct) is not null)
                    continue;
                var current = await db.Orgs.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == org.Id, ct);
                if (current.SubscriptionId != org.SubscriptionId ||
                    current.SubscriptionStatus is not (SubscriptionStatus.Active or SubscriptionStatus.Trialing or SubscriptionStatus.PastDue) ||
                    CommercialPricing.PerPropertyPrice(configuration, CommercialAddon.Channels, current.PlanTier) is not { } price)
                    continue;
                var paid = current.CommercialPaidAddonsJson?.Contains(channels, StringComparison.Ordinal) == true;
                var quantity = paid ? Math.Max(1, await BilledPropertiesAsync(db, org.Id, ct)) : 0;
                await stripe.SetSubscriptionItemQuantityAsync(current.SubscriptionId!, price, quantity, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Could not update the per-property channel manager quantity of org {OrgId}", org.Id);
                failures.Add(ex);
            }
        }
    }

    public static Task<int> BilledPropertiesAsync(AppDbContext db, Guid orgId, CancellationToken ct) =>
        db.Properties.IgnoreQueryFilters()
            .CountAsync(p => p.OrgId == orgId && p.IsActive && !p.IsDeleted && !p.IsPaused && !p.IsTestData, ct);
}
