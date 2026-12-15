using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Stripe;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;

namespace Casazen.Infrastructure.Services;

public sealed record CommercialAddonQuote(string PlanTier, decimal UnitPriceMonthly, int? Quantity, bool PerUnitUsage,
    decimal? PropertyUnitPriceMonthly = null, int? PropertyQuantity = null);

public sealed record CommercialAddonPurchaseResult(string Status, string? PaymentUrl = null);

/// <summary>Applies an add-on and its recurring prices to the workspace subscription. The subscription webhook grants access.</summary>
public sealed class CommercialAddonPurchaseService(AppDbContext db, IConfiguration configuration, IStripeClient? stripeClient = null)
{
    public async Task<int> BillablePropertyCountAsync(Guid orgId, CancellationToken ct) =>
        Math.Max(1, await CommercialUsageJob.BilledPropertiesAsync(db, orgId, ct));

    public Task<bool> UsesMeteredAgencyBillingAsync(Org org, CancellationToken ct) =>
        org.PlanTier == PlanTier.Agency && org.SubscriptionId is not null && db.Database.IsRelational()
            ? db.Database.SqlQuery<string>($"""
                SELECT "SubscriptionId" AS "Value" FROM "AgencyUsageContracts"
                WHERE "OrgId" = {org.Id} AND "SubscriptionId" = {org.SubscriptionId} AND "EndedAt" IS NULL
                """).AnyAsync(ct)
            : Task.FromResult(false);

    public async Task<CommercialAddonPurchaseResult> PurchaseAsync(Guid orgId, string userId, string code, CommercialAddonQuote quote, CancellationToken ct)
    {
        if (CommercialPricing.SeparateFiscalModule(configuration, code)) throw Unavailable();
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.OrgBillingCheckout, orgId.ToString("N")));
        var org = await db.Orgs.AsNoTracking().SingleOrDefaultAsync(o => o.Id == orgId, ct);
        var access = CommercialEntitlements.Resolve(org, configuration);
        if (org is null || !access.Active || string.IsNullOrEmpty(org.SubscriptionId) || string.IsNullOrEmpty(org.StripeCustomerId) ||
            org.SubscriptionStatus is not (SubscriptionStatus.Active or SubscriptionStatus.Trialing))
            throw SubscriptionRequired();

        var addon = CommercialAddon.For(org.CommercialCatalog).SingleOrDefault(a => a.Code == code);
        var currentArea = await db.Users.Where(u => u.OrgId == org.Id && u.Id == userId)
            .Select(u => u.RentalType).SingleOrDefaultAsync(ct);
        var area = currentArea?.ToString() ?? CommercialSignup.Read(org.CommercialSignupJson)?.RentalType ?? "Both";
        if (addon is null || !addon.AppliesTo(area) || !CommercialAddon.AvailableOnTier(org.PlanTier, code, org.CommercialCatalog) || !CommercialPricing.IsEnabled(configuration, code))
            throw Unavailable();

        if (code == CommercialAddon.Sdi && !access.Modules.Contains(CommercialAddon.Fiscal))
            throw new DomainRuleException("addon_requires_other", "AddonRequiresOther", CommercialAddon.Fiscal);

        var client = stripeClient ?? new StripeClient(configuration["Stripe:SecretKey"]);
        var gateway = new SubscriptionService(client);
        var subscription = await StripeBillingService.ReadSubscriptionAsync(client, org.SubscriptionId,
            new SubscriptionGetOptions { Expand = ["latest_invoice"] }, ct);
        var meteredContract = await UsesMeteredAgencyBillingAsync(org, ct);
        var purchase = Prepare(configuration, org, code, subscription, meteredContract);
        if (purchase.Result is not null) return purchase.Result;

        var amount = purchase.Metered
            ? AgencyUsagePricing.AddonAmount(configuration, code)
            : CommercialPricing.Offer(configuration, code, org.PlanTier).GetValue<decimal?>("PriceMonthly");
        ValidateQuote(quote, org.PlanTier, purchase, amount);
        var items = new List<SubscriptionItemOptions>
        {
            new() { Id = purchase.ItemId, Price = purchase.PriceId, Quantity = purchase.Quantity },
        };
        var perProperty = code == CommercialAddon.Channels && org.CommercialCatalog >= CommercialCatalogs.Addons2026 && org.PlanTier != PlanTier.Agency
            ? CommercialPricing.PerPropertyPrice(configuration, code, org.PlanTier) : null;
        if (perProperty is not null)
        {
            var perUnit = CommercialPricing.Offer(configuration, code, org.PlanTier).GetValue<decimal?>("PricePerPropertyMonthly");
            var count = await BillablePropertyCountAsync(org.Id, ct);
            if (perUnit is not > 0 || quote.PropertyUnitPriceMonthly != perUnit || quote.PropertyQuantity != count)
                throw QuoteChanged();
            if (BillingPrices.TierOf(configuration, perProperty) is not null ||
                CommercialAddon.For(org.CommercialCatalog).Any(a => CommercialPricing.Price(configuration, a.Code, org.PlanTier) == perProperty))
                throw Unavailable();
            await ValidateLicensedPriceAsync(client, perProperty, perUnit.Value, ct);
            var prior = subscription.Items.Data.Where(item => item.Price?.Id == perProperty).ToArray();
            if (prior.Length > 1) throw Unavailable();
            items.Add(new SubscriptionItemOptions { Id = prior.SingleOrDefault()?.Id, Price = perProperty, Quantity = count });
        }
        else if (quote.PropertyUnitPriceMonthly is not null || quote.PropertyQuantity is not null ||
                 (code == CommercialAddon.Channels && org.PlanTier != PlanTier.Agency && org.CommercialCatalog >= CommercialCatalogs.Addons2026 &&
                  CommercialPricing.Offer(configuration, code, org.PlanTier).GetValue<decimal?>("PricePerPropertyMonthly") > 0))
            throw QuoteChanged();

        if (purchase.Metered)
            await AgencyUsagePricing.ValidateAsync(client, configuration, code, ct);
        else
            await ValidateLicensedPriceAsync(client, purchase.PriceId!, quote.UnitPriceMonthly, ct);

        var options = new SubscriptionUpdateOptions
        {
            Items = items,
            PaymentBehavior = "pending_if_incomplete",
            ProrationBehavior = "always_invoice",
            Expand = ["latest_invoice"],
        };
        Subscription updated;
        try
        {
            updated = await gateway.UpdateAsync(subscription.Id, options, new RequestOptions
            {
                IdempotencyKey = $"addon-{subscription.Id}-{code}-{subscription.LatestInvoiceId}-{purchase.PriceId}-{purchase.Quantity}-{perProperty}-{quote.PropertyQuantity}",
            }, ct);
        }
        catch (StripeException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.PaymentRequired)
        {
            throw new DomainConflictException("commercial_payment_required", "CommercialPaymentRequired");
        }
        if (transaction is not null) await transaction.CommitAsync(ct);
        return updated.PendingUpdate is null ? new("processing") : PendingPayment(updated);
    }

    private async Task ValidateLicensedPriceAsync(IStripeClient client, string priceId, decimal unitAmount, CancellationToken ct)
    {
        var price = await new PriceService(client).GetAsync(priceId, cancellationToken: ct);
        var taxBehavior = configuration.GetValue<bool>("Billing:PricesIncludeVat") ? "inclusive" : "exclusive";
        if (!price.Active || price.Currency != "eur" || price.TaxBehavior != taxBehavior || price.BillingScheme != "per_unit" ||
            price.Recurring is not { Interval: "month", IntervalCount: 1, UsageType: "licensed" } ||
            price.UnitAmountDecimal != unitAmount * 100)
            throw Unavailable();
    }

    internal static void ValidateQuote(CommercialAddonQuote quote, PlanTier tier, Purchase purchase, decimal? amount)
    {
        if (amount is not > 0 || amount != quote.UnitPriceMonthly || quote.PlanTier != tier.ToString() ||
            quote.Quantity != purchase.Quantity || quote.PerUnitUsage != purchase.Metered)
            throw QuoteChanged();
    }

    internal sealed record Purchase(string? PriceId = null, long? Quantity = null, bool Metered = false,
        CommercialAddonPurchaseResult? Result = null, string? ItemId = null);

    internal static Purchase Prepare(IConfiguration config, Org org, string code, Subscription subscription, bool meteredContract = false)
    {
        if (CommercialPricing.SeparateFiscalModule(config, code)) throw Unavailable();
        if (subscription.Id != org.SubscriptionId || subscription.CustomerId != org.StripeCustomerId ||
            subscription.Status is not ("active" or "trialing") ||
            (subscription.Metadata?.TryGetValue("orgId", out var workspace) == true && workspace != org.Id.ToString()) ||
            subscription.Items?.HasMore != false)
            throw SubscriptionRequired();

        var baseItems = subscription.Items.Data.Where(item => BillingPrices.TierOf(config, item.Price?.Id) is not null).ToArray();
        if (baseItems.Length != 1) throw SubscriptionRequired();
        if (BillingPrices.TierOf(config, baseItems[0].Price.Id) != org.PlanTier) throw QuoteChanged();
        if (!CommercialAddon.AvailableOnTier(org.PlanTier, code, org.CommercialCatalog)) throw Unavailable();

        var selection = CommercialSignup.Read(org.CommercialSignupJson);
        if (selection is not null && subscription.Metadata?.GetValueOrDefault("commercialConfiguration") != selection.Fingerprint)
            throw SubscriptionRequired();

        var metered = AgencyUsagePricing.MatchesPriceId(config, AgencyUsagePricing.Base, baseItems[0].Price.Id);
        if (metered != meteredContract) throw QuoteChanged();
        if (metered != (subscription.Metadata?.GetValueOrDefault(AgencyUsagePricing.MetadataKey) == AgencyUsagePricing.Version))
            throw Unavailable();
        if (code == CommercialAddon.Sdi && !CommercialPricing.IsIncluded(org.PlanTier, CommercialAddon.Fiscal, org.CommercialCatalog))
        {
            var fiscalPrice = metered ? AgencyUsagePricing.PriceId(config, CommercialAddon.Fiscal) : CommercialPricing.Price(config, CommercialAddon.Fiscal, org.PlanTier);
            if (fiscalPrice is null || !subscription.Items.Data.Any(i => i.Price?.Id == fiscalPrice && (metered || i.Quantity >= baseItems[0].Quantity)))
                throw new DomainRuleException("addon_requires_other", "AddonRequiresOther", CommercialAddon.Fiscal);
        }
        if (CommercialPricing.IsIncluded(org.PlanTier, code, org.CommercialCatalog))
            return new(Result: new("already_active"));

        var price = metered ? AgencyUsagePricing.PriceId(config, code) : CommercialPricing.Price(config, code, org.PlanTier);
        if (price is null || (metered && !AgencyUsagePricing.Available(config, code, org.CommercialCatalog))) throw Unavailable();
        // A price shared by multiple products cannot identify the paid add-on to the webhook.
        if (BillingPrices.TierOf(config, price) is not null || CommercialAddon.For(org.CommercialCatalog).Any(other => other.Code != code &&
            (metered ? AgencyUsagePricing.MatchesPriceId(config, other.Code, price) : CommercialPricing.Price(config, other.Code, org.PlanTier) == price)))
            throw Unavailable();
        var quantity = org.PlanTier == PlanTier.Agency ? org.CommercialRoomAllowance : 1;
        if (!metered && (quantity < 1 || baseItems[0].Quantity != quantity)) throw QuoteChanged();
        var existing = subscription.Items.Data.Where(item => metered
            ? AgencyUsagePricing.MatchesPriceId(config, code, item.Price?.Id)
            : item.Price?.Id == price).ToArray();
        if (existing.Length > 1) throw Unavailable();
        var item = existing.SingleOrDefault();
        if (item is not null && (metered || item.Quantity >= quantity))
            return new(Result: new("already_active"));

        if (subscription.PendingUpdate is { } pending)
        {
            if (pending.SubscriptionItems?.Any(i => i.Price?.Id == price) == true)
                return new(Result: PendingPayment(subscription));
            throw new DomainConflictException("commercial_update_pending", "CommercialUpdatePending");
        }

        return new(price, metered ? null : quantity, metered, ItemId: item?.Id);
    }

    private static CommercialAddonPurchaseResult PendingPayment(Subscription subscription) =>
        subscription.LatestInvoice?.HostedInvoiceUrl is { Length: > 0 } url
            ? new("payment_required", url)
            : throw new DomainConflictException("commercial_update_pending", "CommercialUpdatePending");

    private static DomainConflictException QuoteChanged() => new("commercial_quote_changed", "CommercialQuoteChanged");
    private static DomainConflictException SubscriptionRequired() => new("subscription_required", "SubscriptionRequired");
    private static DomainRuleException Unavailable() => new("commercial_addon_unavailable", BillingPrices.PlanUnavailableMessageKey);
}
