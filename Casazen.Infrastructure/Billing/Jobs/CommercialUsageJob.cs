using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Jobs;

public sealed class CommercialUsageJob(
    AppDbContext db,
    IStripeBillingService stripe,
    IConfiguration configuration,
    ILogger<CommercialUsageJob> logger)
{
    [DisableConcurrentExecution(300)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        List<Exception> failures = [];
        await SyncChannelPropertiesAsync(failures, ct);
        if (failures.Count > 0) throw new AggregateException(failures);
    }

    public async Task SyncChannelPropertiesAsync(List<Exception> failures, CancellationToken ct)
    {
        // The per-property line is separate from the monthly price. Once that price is gone the add-on is no longer paid,
        // and this job removes the line the subscription event did not already drop.
        const string channels = "\"" + CommercialAddon.Channels + "\"";
        var orgs = await db.Orgs.IgnoreQueryFilters().AsNoTracking()
            .Where(o => o.CommercialCatalog >= CommercialCatalogs.Addons2026 && o.CommercialCatalog < CommercialCatalogs.Base31 &&
                        !o.IsAgency && o.CommercialPaymentConfirmed &&
                        o.SubscriptionId != null &&
                        (o.SubscriptionStatus == SubscriptionStatus.Active || o.SubscriptionStatus == SubscriptionStatus.Trialing || o.SubscriptionStatus == SubscriptionStatus.PastDue) &&
                        ((o.CommercialPaidAddonsJson != null && o.CommercialPaidAddonsJson.Contains(channels)) ||
                         (o.CommercialSignupJson != null && o.CommercialSignupJson.Contains(channels))))
            .Select(o => new { o.Id, o.PlanTier, o.CommercialCatalog, o.SubscriptionId, o.CommercialPaidAddonsJson })
            .ToListAsync(ct);

        foreach (var org in orgs)
        {
            // Signup also records the included modules. They have no per-property item to sync.
            if (CommercialPricing.IsIncluded(org.PlanTier, CommercialAddon.Channels, org.CommercialCatalog) ||
                CommercialPricing.PerPropertyPrice(configuration, CommercialAddon.Channels, org.PlanTier) is not { } price)
                continue;
            var paid = org.CommercialPaidAddonsJson?.Contains(channels, StringComparison.Ordinal) == true;
            try
            {
                var quantity = paid ? Math.Max(1, await BilledPropertiesAsync(db, org.Id, ct)) : 0;
                await stripe.SetSubscriptionItemQuantityAsync(org.SubscriptionId!, price, quantity, ct);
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
