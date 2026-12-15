using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Stripe;
using Stripe.Checkout;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;

namespace Casazen.Infrastructure.Services;

public sealed record FiscalOffer(decimal PriceMonthly, bool PerUnit, bool IncludesVat, string Version);

/// <summary>Purchases change Stripe only. The subscription webhook is the sole writer of the entitlement.</summary>
public sealed class FiscalAddonService(AppDbContext db, IConfiguration config, IStripeBillingService billing,
    IBillingEntryGate gate, PublicSiteLinks links, CommercialAddonPurchaseService purchases) : IFiscalAddonService
{
    internal const string Code = "fiscal";
    internal static string StandaloneKey(string price) => "fiscal-only:" + price;

    internal static string? VatPrice(IConfiguration config) =>
        CommercialPricing.Price(config, CommercialAddon.Sdi);

    private static string[] RequiredLines(Org org, IConfiguration config) => SdiSendUsage.Enabled(config)
        ? [CommercialAddon.Sdi] : org.OrgType == OrgType.Host && org.CommercialCatalog >= CommercialCatalogs.Addons2026
        ? [Code, CommercialAddon.Sdi] : [Code];

    // The host's catalog governs SDI. The separate supplier contract grants delegated invoicing with one fiscal line.
    public static bool Active(Org org, IConfiguration configuration) =>
        org.OrgType == OrgType.Host
            ? CommercialModuleAccess.Allows(org, CommercialAddon.Sdi, configuration)
            : org.OrgType == OrgType.Supplier && org.IsActive && org.CommercialPaymentConfirmed &&
                org.SubscriptionStatus is (SubscriptionStatus.Active or SubscriptionStatus.Trialing) &&
                !string.IsNullOrWhiteSpace(org.SubscriptionId) && CommercialPricing.IsEnabled(configuration, Code) &&
                CommercialEntitlements.ReadPaidModules(org.CommercialPaidAddonsJson).Contains(Code);

    public async Task<bool> IsActiveAsync(Guid orgId, CancellationToken ct = default) =>
        await db.Orgs.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orgId, ct) is { } org && Active(org, config);

    private static int Quantity(Org org) => org.OrgType == OrgType.Host && org.PlanTier == PlanTier.Agency ? org.CommercialRoomAllowance : 1;

    private sealed record Line(string Code, string Price, decimal Amount);

    private static List<Line> Lines(Org org, bool metered, IConfiguration config)
    {
        if (SdiSendUsage.Enabled(config))
        {
            if (!org.HasPartitaIva || SdiSendUsage.VatHash(org.PartitaIvaNumber) == null ||
                config.GetValue("Billing:Addons:sdi:PriceMonthly", SdiSendUsage.MonthlyPrice) != SdiSendUsage.MonthlyPrice ||
                !CommercialPricing.IsEnabled(config, CommercialAddon.Sdi) || VatPrice(config) is not { } id ||
                BillingPrices.TierOf(config, id) != null || CommercialAddon.All.Any(other =>
                    other.Code != CommercialAddon.Sdi && CommercialPricing.Price(config, other.Code, org.PlanTier) == id ||
                    AgencyUsagePricing.MatchesPriceId(config, other.Code, id)))
                return [];
            return [new Line(CommercialAddon.Sdi, id, SdiSendUsage.MonthlyPrice)];
        }
        var lines = new List<Line>();
        var paid = CommercialEntitlements.ReadPaidModules(org.CommercialPaidAddonsJson);
        foreach (var code in RequiredLines(org, config))
        {
            if (!CommercialPricing.IsEnabled(config, code)) return [];
            if (org.OrgType == OrgType.Host && (CommercialPricing.IsIncluded(org.PlanTier, code, org.CommercialCatalog) || paid.Contains(code))) continue;
            var price = metered ? AgencyUsagePricing.PriceId(config, code)
                : CommercialPricing.Price(config, code, org.PlanTier);
            var amount = metered ? AgencyUsagePricing.AddonAmount(config, code)
                : CommercialPricing.Offer(config, code, org.PlanTier).GetValue<decimal?>("PriceMonthly");
            if (price is null || amount is not > 0 || BillingPrices.TierOf(config, price) is not null ||
                CommercialAddon.For(org.CommercialCatalog).Any(other => other.Code != code &&
                    (metered ? AgencyUsagePricing.MatchesPriceId(config, other.Code, price) : CommercialPricing.Price(config, other.Code, org.PlanTier) == price)))
                return [];
            lines.Add(new Line(code, price, amount.Value));
        }
        return lines;
    }

    internal static FiscalOffer? Offer(Org org, bool metered, IConfiguration config)
    {
        if (!org.IsActive || Active(org, config)) return null;
        if (org.OrgType == OrgType.Supplier && (org.CommercialSignupJson is not null || BillingSubscriptionPolicy.BlocksNewCheckout(org))) return null;
        if (org.OrgType == OrgType.Host && (org.SubscriptionStatus is not (SubscriptionStatus.Active or SubscriptionStatus.Trialing)
            || string.IsNullOrEmpty(org.SubscriptionId) || string.IsNullOrEmpty(org.StripeCustomerId)
            || !CommercialEntitlements.HasConfirmedPlan(org))) return null;
        var lines = Lines(org, metered, config);
        if (lines.Count == 0 || lines.Select(l => l.Price).Distinct().Count() != lines.Count) return null;
        var quantity = metered || SdiSendUsage.Enabled(config) ? 1 : Quantity(org);
        if (quantity < 1) return null;
        var amount = lines.Sum(line => line.Amount) * quantity;
        var vat = config.GetValue<bool>("Billing:PricesIncludeVat");
        var prices = string.Join(",", lines.Select(l => l.Price));
        var version = FormattableString.Invariant($"{org.Id}:{org.SubscriptionId}:{prices}:{amount}:{metered}:{quantity}:{vat}:{SdiSendUsage.VatHash(org.PartitaIvaNumber)}");
        return new FiscalOffer(amount, metered && !SdiSendUsage.Enabled(config), vat,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(version))));
    }

    public async Task<FiscalOffer?> GetOfferAsync(Guid id, OrgType type, CancellationToken ct) =>
        await db.Orgs.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id && o.OrgType == type, ct) is { } org ? Offer(org, await purchases.UsesMeteredAgencyBillingAsync(org, ct), config) : null;

    public async Task<string?> ActivateAsync(Guid id, OrgType type, string version, CancellationToken ct)
    {
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.OrgBillingCheckout, id.ToString("N")));
        var org = await db.Orgs.FirstOrDefaultAsync(o => o.Id == id && o.OrgType == type, ct);
        if (org is null) throw AgencyUsagePricing.Unavailable();
        await db.Entry(org).ReloadAsync(ct);
        var metered = await purchases.UsesMeteredAgencyBillingAsync(org, ct);
        var offer = Offer(org, metered, config);
        if (offer is null || offer.Version != version || !links.IsConfigured) throw AgencyUsagePricing.Unavailable();
        await gate.AssertCanChargeAsync(ct);
        var lines = Lines(org, metered, config);
        var client = new StripeClient(config["Stripe:SecretKey"]);
        foreach (var line in lines)
        {
            if (offer.PerUnit)
            {
                await AgencyUsagePricing.ValidateAsync(client, config, line.Code, ct);
                continue;
            }
            var item = await new PriceService(client).GetAsync(line.Price, cancellationToken: ct);
            if (!item.Active || item.BillingScheme != "per_unit" || item.Currency != "eur" || item.UnitAmountDecimal != line.Amount * 100 ||
                item.TaxBehavior != (offer.IncludesVat ? "inclusive" : "exclusive") ||
                item.Recurring is not { Interval: "month", IntervalCount: 1, UsageType: "licensed" })
                throw AgencyUsagePricing.Unavailable();
        }
        var result = type == OrgType.Supplier
            ? await SupplierCheckoutAsync(org, client, lines.Single().Price, ct)
            : await AddToPlanAsync(org, client, lines, offer, metered, ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return result;
    }

    private async Task<string> SupplierCheckoutAsync(Org org, StripeClient client, string price, CancellationToken ct)
    {
        var customer = org.StripeCustomerId = await billing.EnsureCustomerAsync(org, ct);
        await db.SaveChangesAsync(ct);
        if ((await billing.ListSubscriptionsAsync(customer, ct)).Any(s => BillingSubscriptionPolicy.BlocksNewCheckout(s.Status)))
            throw AgencyUsagePricing.Unavailable();
        var key = StandaloneKey(price);
        var success = links.SupplierFiscalReturn(true);
        var open = await billing.ListOpenCheckoutSessionsAsync(customer, ct);
        if (open.Any(s => s.ConfigurationKey != key || s.ReturnUrl != success)) throw AgencyUsagePricing.Unavailable();
        if (open.FirstOrDefault() is { } existing) return existing.Url;
        var options = StripeBillingService.BuildCheckoutSessionOptions(customer, price, success, links.SupplierFiscalReturn(false),
            new() { ["orgId"] = org.Id.ToString(), ["commercialConfiguration"] = key });
        var session = await new SessionService(client).CreateAsync(options, cancellationToken: ct);
        return session.Url ?? throw AgencyUsagePricing.Unavailable();
    }

    private async Task<string?> AddToPlanAsync(Org org, StripeClient client, List<Line> lines, FiscalOffer offer, bool metered, CancellationToken ct)
    {
        var service = new SubscriptionService(client);
        var current = await StripeBillingService.ReadSubscriptionAsync(client, org.SubscriptionId!, new SubscriptionGetOptions(), ct);
        var baseItems = current.Items.Data.Where(i => billing.MapPriceIdToTier(i.Price?.Id).HasValue).ToArray();
        var quantity = Quantity(org);
        if (current.CustomerId != org.StripeCustomerId || current.Status is not ("active" or "trialing") ||
            current.CancelAtPeriodEnd || current.PendingUpdate is not null || current.Items.HasMore ||
            current.Items.Data.Any(i => lines.Any(l => l.Price == i.Price.Id)) ||
            baseItems.Length != 1 || billing.MapPriceIdToTier(baseItems[0].Price.Id) != org.PlanTier ||
            (!metered && baseItems[0].Quantity != quantity))
            throw AgencyUsagePricing.Unavailable();
        if (metered != AgencyUsagePricing.MatchesPriceId(config, AgencyUsagePricing.Base, baseItems[0].Price.Id) ||
            metered != (current.Metadata?.GetValueOrDefault(AgencyUsagePricing.MetadataKey) == AgencyUsagePricing.Version))
            throw AgencyUsagePricing.Unavailable();
        foreach (var code in RequiredLines(org, config))
        {
            if (CommercialPricing.IsIncluded(org.PlanTier, code, org.CommercialCatalog) || lines.Any(l => l.Code == code)) continue;
            var price = CommercialPricing.Price(config, code, org.PlanTier);
            if (!current.Items.Data.Any(i => offer.PerUnit
                ? AgencyUsagePricing.MatchesPriceId(config, code, i.Price?.Id)
                : price is not null && i.Price?.Id == price && i.Quantity >= quantity))
                throw AgencyUsagePricing.Unavailable();
        }
        if (CommercialSignup.Read(org.CommercialSignupJson) is { } selection &&
            current.Metadata?.GetValueOrDefault("commercialConfiguration") != selection.Fingerprint)
            throw AgencyUsagePricing.Unavailable();
        var updated = await service.UpdateAsync(current.Id, new SubscriptionUpdateOptions
        {
            Items = lines.Select(l => new SubscriptionItemOptions { Price = l.Price, Quantity = offer.PerUnit ? null : SdiSendUsage.Enabled(config) ? 1 : quantity }).ToList(),
            ProrationBehavior = "always_invoice",
            PaymentBehavior = "pending_if_incomplete",
            Expand = ["latest_invoice"],
        }, new RequestOptions { IdempotencyKey = $"fiscal:{offer.Version}:{current.LatestInvoiceId}" }, ct);
        return updated.PendingUpdate is null ? null : updated.LatestInvoice?.HostedInvoiceUrl ?? throw AgencyUsagePricing.Unavailable();
    }
}
