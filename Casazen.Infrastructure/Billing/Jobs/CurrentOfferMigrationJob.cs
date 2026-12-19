using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Billing.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Stripe;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;
using SubscriptionStatus = Casazen.Core.Entities.Enums.SubscriptionStatus;

namespace Casazen.Infrastructure.Billing.Jobs;

public sealed record CurrentOfferMigrationResult(int Moved, int Skipped);

public sealed class CurrentOfferMigrationJob(
    AppDbContext db,
    IConfiguration configuration,
    IFeatureFlags featureFlags,
    ILogger<CurrentOfferMigrationJob> logger,
    IStripeClient? stripeClient = null)
{
    [DisableConcurrentExecution(600)]
    public async Task<CurrentOfferMigrationResult> ExecuteAsync(CancellationToken ct)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.CurrentOfferOnly))
            return new(0, 0);

        var ids = await db.Orgs.IgnoreQueryFilters().AsNoTracking()
            .Where(o => o.OrgType == OrgType.Host && o.CommercialCatalog != CommercialCatalogs.Base31)
            .OrderBy(o => o.CreatedAt).Select(o => o.Id).ToListAsync(ct);
        int moved = 0, skipped = 0;
        foreach (var id in ids)
        {
            try
            {
                if (await MoveAsync(id, ct)) moved++;
                else skipped++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                skipped++;
                logger.LogError(ex, "Could not move org {OrgId} to the current price list", id);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
        if (moved > 0 || skipped > 0)
            logger.LogInformation("Current price list: {Moved} workspaces moved, {Skipped} left for the next run", moved, skipped);
        return new(moved, skipped);
    }

    private async Task<bool> MoveAsync(Guid orgId, CancellationToken ct)
    {
        // Same lock as checkout and the subscription webhook: a webhook delivered during the change waits, then reads the new items.
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.OrgBillingCheckout, orgId.ToString("N")));
        var org = await db.Orgs.IgnoreQueryFilters().SingleOrDefaultAsync(o => o.Id == orgId, ct);
        if (org is null || org.CommercialCatalog == CommercialCatalogs.Base31) return false;
        await db.Entry(org).ReloadAsync(ct);

        // Incomplete and unpaid subscriptions can still be charged on Stripe: they wait like past_due ones and are never dropped.
        var paying = BillingSubscriptionPolicy.BlocksNewCheckout(org);
        if (!paying && CommercialEntitlements.Resolve(org, configuration).Active)
        {
            // Base requires a Stripe subscription. A workspace activated without one would lose its access.
            logger.LogWarning("Org {OrgId} is active without a Stripe subscription and stays on its offer", org.Id);
            return false;
        }

        if (paying)
        {
            if (!await MoveSubscriptionAsync(org, ct)) return false;
        }
        else
            MoveWithoutSubscription(org);

        org.CommercialCatalog = CommercialCatalogs.Base31;
        org.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        logger.LogInformation("Org {OrgId} moved to the current price list", org.Id);
        return true;
    }

    private static void MoveWithoutSubscription(Org org)
    {
        // An unpaid selection of an earlier offer cannot be bought any more: the owner chooses again on the current list.
        org.CommercialSignupJson = null;
        org.CommercialPaidAddonsJson = null;
        org.CommercialPaymentConfirmed = false;
        org.CommercialRoomAllowance = 0;
        org.CommercialVatAllowance = 0;
        org.IsAgency = org.PlanTier == PlanTier.Agency;
        if (org.PlanTier is not PlanTier.Agency) org.PlanTier = PlanTier.Starter;
    }

    private async Task<bool> MoveSubscriptionAsync(Org org, CancellationToken ct)
    {
        var client = stripeClient ?? new StripeClient(configuration["Stripe:SecretKey"]);
        var subscription = await StripeBillingService.ReadSubscriptionAsync(client, org.SubscriptionId!, null, ct);
        if (subscription.Id != org.SubscriptionId || subscription.CustomerId != org.StripeCustomerId ||
            subscription.Status is not ("active" or "trialing") || subscription.PendingUpdate is not null ||
            subscription.Items is not { HasMore: false, Data.Count: > 0 } ||
            subscription.Items.Data.Any(i => i.Price?.Recurring is not { Interval: "month", IntervalCount: 1 }))
        {
            logger.LogWarning("Subscription {SubscriptionId} of org {OrgId} cannot change price list now", subscription.Id, org.Id);
            return false;
        }

        var paid = CommercialEntitlements.ReadPaidModules(org.CommercialPaidAddonsJson);
        var billed = await CommercialUsageJob.BilledPropertiesAsync(db, org.Id, ct);
        var signup = CurrentOfferTransition.Signup(org, billed,
            CurrentOfferTransition.KeepsModule(org, CommercialAddon.Ai, paid),
            CurrentOfferTransition.KeepsModule(org, CommercialAddon.Sdi, paid));
        if (signup.Validate(CommercialCatalogs.Base31) is { } invalid)
            throw new InvalidOperationException($"Current offer for org {org.Id} is invalid: {invalid}");

        var lines = Base31StripePricing.Lines(signup).ToList();
        foreach (var line in lines)
            await Base31StripePricing.ValidateAsync(client, configuration, line.Code, ct);

        // Stripe refuses clear_usage on flexible billing mode, where a metered item is removed without it.
        var flexible = subscription.BillingMode?.Type == "flexible";
        var options = new SubscriptionUpdateOptions
        {
            Items =
            [
                .. subscription.Items.Data.Select(item => new SubscriptionItemOptions
                {
                    Id = item.Id, Deleted = true, ClearUsage = item.Price.Recurring.UsageType == "metered" && !flexible ? true : null,
                }),
                .. lines.Select(line => new SubscriptionItemOptions
                {
                    Price = Base31StripePricing.PriceId(configuration, line.Code), Quantity = line.Quantity,
                }),
            ],
            // The new amounts start at the next renewal: the current period was paid on the earlier offer.
            ProrationBehavior = "none",
            Metadata = new Dictionary<string, string>
            {
                ["orgId"] = org.Id.ToString(),
                [Base31StripePricing.CatalogKey] = Base31StripePricing.Version,
                ["commercialConfiguration"] = signup.Fingerprint,
                [AgencyUsagePricing.MetadataKey] = "",
            },
        };
        if (CurrentOfferTransition.IsDesignPartner(org, configuration))
            options.Discounts = [new SubscriptionDiscountOptions { Coupon = await DesignPartnerCouponAsync(client, ct) }];

        var updated = await new SubscriptionService(client).UpdateAsync(subscription.Id, options,
            new RequestOptions { IdempotencyKey = IdempotencyKey(subscription.Id, options) }, ct);
        var contract = Base31StripePricing.Read(configuration, WithSignup(org, signup), updated)
            ?? throw new InvalidOperationException($"Subscription {updated.Id} does not match the current offer after the change");

        if (db.Database.IsRelational())
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "AgencyUsageContracts" SET "EndedAt" = {DateTime.UtcNow}
                WHERE "OrgId" = {org.Id} AND "SubscriptionId" = {subscription.Id} AND "EndedAt" IS NULL
                """, ct);
        org.CommercialSignupJson = signup.Serialize();
        org.PlanTier = contract.Tier;
        org.IsAgency = contract.Tier == PlanTier.Agency;
        org.CommercialRoomAllowance = contract.Properties;
        org.CommercialVatAllowance = (int)(contract.Sdi?.Quantity ?? 0);
        org.CommercialPaidAddonsJson = JsonSerializer.Serialize(
            new[] { (contract.Ai, CommercialAddon.Ai), (contract.Sdi, CommercialAddon.Sdi) }.Where(m => m.Item1 is not null).Select(m => m.Item2));
        org.CommercialPaymentConfirmed = true;
        return true;
    }

    // Stripe keeps a key with the parameters of its first use, also when that request failed:
    // the key changes with the request so a corrected retry is not refused.
    internal static string IdempotencyKey(string subscriptionId, SubscriptionUpdateOptions options)
    {
        var request = string.Join('|',
            options.Items.Select(i => $"{i.Id}:{i.Deleted}:{i.ClearUsage}:{i.Price}:{i.Quantity}")
                .Concat(options.Metadata.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => $"{m.Key}={m.Value}"))
                .Concat((options.Discounts ?? []).Select(d => d.Coupon))
                .Append(options.ProrationBehavior));
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(request)));
        return $"current-offer-{subscriptionId}-{hash}";
    }

    private static Org WithSignup(Org org, CommercialSignup signup) => new()
    {
        Id = org.Id,
        StripeCustomerId = org.StripeCustomerId,
        CommercialSignupJson = signup.Serialize(),
    };

    private static async Task<string> DesignPartnerCouponAsync(IStripeClient client, CancellationToken ct)
    {
        var coupons = new CouponService(client);
        Coupon coupon;
        try
        {
            coupon = await coupons.GetAsync(CurrentOfferTransition.DesignPartnerCoupon, cancellationToken: ct);
        }
        catch (StripeException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.NotFound)
        {
            coupon = await coupons.CreateAsync(new CouponCreateOptions
            {
                Id = CurrentOfferTransition.DesignPartnerCoupon,
                Name = "Design Partner",
                PercentOff = CurrentOfferTransition.DesignPartnerPercentOff,
                Duration = "repeating",
                DurationInMonths = CurrentOfferTransition.DesignPartnerMonths,
            }, new RequestOptions { IdempotencyKey = CurrentOfferTransition.DesignPartnerCoupon }, ct);
        }
        return CurrentOfferTransition.IsDesignPartnerCoupon(coupon)
            ? coupon.Id
            : throw new InvalidOperationException($"Stripe coupon {coupon.Id} does not carry the design partner terms");
    }
}
