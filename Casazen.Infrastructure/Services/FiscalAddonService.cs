using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Stripe;
using Stripe.Checkout;

namespace Casazen.Infrastructure.Services;

public sealed record FiscalOffer(decimal PriceMonthly, bool PerUnit, bool IncludesVat, string Version);

/// <summary>Purchases change Stripe only. The subscription webhook is the sole writer of the entitlement.</summary>
public sealed class FiscalAddonService(AppDbContext db, IConfiguration config, IStripeBillingService billing,
    IBillingEntryGate gate, PublicSiteLinks links) : IFiscalAddonService
{
    internal const string Code = "fiscal";
    internal static string StandaloneKey(string price) => "fiscal-only:" + price;

    private static string[] Paid(Org org) => JsonSerializer.Deserialize<string[]>(org.CommercialPaidAddonsJson ?? "[]") ?? [];
    private static bool RequiresSdi(Org org) => org.OrgType == OrgType.Host && org.CommercialCatalog >= CommercialCatalogs.Addons2026;

    public static bool Active(Org org) =>
        org.SubscriptionStatus is SubscriptionStatus.Active or SubscriptionStatus.Trialing &&
        !string.IsNullOrEmpty(org.SubscriptionId) &&
        (org.CommercialSignupJson is null || org.CommercialPaymentConfirmed) &&
        Paid(org).Contains(Code) && (!RequiresSdi(org) || Paid(org).Contains(CommercialAddon.Sdi));

    public async Task<bool> IsActiveAsync(Guid orgId, CancellationToken ct = default) =>
        await db.Orgs.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orgId, ct) is { } org && Active(org);

    private static bool Metered(Org org) => org.PlanTier == Casazen.Core.Entities.Enums.PlanTier.Agency &&
        CommercialSignup.Read(org.CommercialSignupJson)?.Profile == "agency";

    private sealed record Line(string Code, string Price, decimal Amount);

    private List<Line> Lines(Org org)
    {
        var lines = new List<Line>();
        string[] required = RequiresSdi(org) ? [Code, CommercialAddon.Sdi] : [Code];
        foreach (var code in required)
        {
            if (org.OrgType == OrgType.Host && Paid(org).Contains(code)) continue;
            if (Metered(org) && AgencyUsagePricing.Included.Contains(code)) continue;
            var price = Metered(org) ? AgencyUsagePricing.PriceId(config, code)
                : CommercialPricing.Price(config, code, org.PlanTier);
            var amount = Metered(org) ? AgencyUsagePricing.AddonAmount(config, code)
                : CommercialPricing.Offer(config, code, org.PlanTier).GetValue<decimal?>("PriceMonthly");
            if (price is null || amount is not > 0 || !CommercialPricing.IsEnabled(config, code)) return [];
            lines.Add(new Line(code, price, amount.Value));
        }
        return lines;
    }

    public FiscalOffer? Offer(Org org)
    {
        if (Active(org)) return null;
        if (org.OrgType == OrgType.Host && (org.SubscriptionStatus is not (SubscriptionStatus.Active or SubscriptionStatus.Trialing)
            || string.IsNullOrEmpty(org.SubscriptionId) || string.IsNullOrEmpty(org.StripeCustomerId)
            || (org.CommercialSignupJson is not null && !org.CommercialPaymentConfirmed))) return null;
        var lines = Lines(org);
        if (lines.Count == 0 || lines.Select(l => l.Price).Distinct().Count() != lines.Count) return null;
        var perUnit = Metered(org);
        var amount = lines.Sum(line => line.Amount);
        var vat = config.GetValue<bool>("Billing:PricesIncludeVat");
        var prices = string.Join(",", lines.Select(l => l.Price));
        var version = FormattableString.Invariant($"{org.Id}:{org.SubscriptionId}:{prices}:{amount}:{perUnit}:{vat}");
        return new FiscalOffer(amount, perUnit, vat,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(version))));
    }

    public async Task<FiscalOffer?> GetOfferAsync(Guid id, OrgType type, CancellationToken ct) =>
        await db.Orgs.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id && o.OrgType == type, ct) is { } org ? Offer(org) : null;

    public async Task<string?> ActivateAsync(Guid id, OrgType type, string version, CancellationToken ct)
    {
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.OrgBillingCheckout, id.ToString("N")));
        var org = await db.Orgs.FirstOrDefaultAsync(o => o.Id == id && o.OrgType == type, ct);
        if (org is null) throw AgencyUsagePricing.Unavailable();
        await db.Entry(org).ReloadAsync(ct);
        var offer = Offer(org);
        if (offer is null || offer.Version != version || !links.IsConfigured) throw AgencyUsagePricing.Unavailable();
        await gate.AssertCanChargeAsync(ct);
        var lines = Lines(org);
        var client = new StripeClient(config["Stripe:SecretKey"]);
        foreach (var line in lines)
        {
            if (offer.PerUnit)
            {
                await AgencyUsagePricing.ValidateAsync(client, config, line.Code, ct);
                continue;
            }
            var item = await new PriceService(client).GetAsync(line.Price, cancellationToken: ct);
            if (!item.Active || item.Currency != "eur" || item.UnitAmountDecimal != line.Amount * 100 ||
                item.TaxBehavior != (offer.IncludesVat ? "inclusive" : "exclusive") ||
                item.Recurring is not { Interval: "month", IntervalCount: 1, UsageType: "licensed" })
                throw AgencyUsagePricing.Unavailable();
        }
        var result = type == OrgType.Supplier && !BillingSubscriptionPolicy.BlocksNewCheckout(org)
            ? await SupplierCheckoutAsync(org, client, lines.Single().Price, ct)
            : await AddToPlanAsync(org, client, lines, offer, ct);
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

    private async Task<string?> AddToPlanAsync(Org org, StripeClient client, List<Line> lines, FiscalOffer offer, CancellationToken ct)
    {
        var service = new SubscriptionService(client);
        var current = await service.GetAsync(org.SubscriptionId, cancellationToken: ct);
        if (current.CustomerId != org.StripeCustomerId || current.Status is not ("active" or "trialing") ||
            current.CancelAtPeriodEnd || current.PendingUpdate is not null || current.Items.HasMore ||
            current.Items.Data.Any(i => lines.Any(l => l.Price == i.Price.Id)) ||
            !current.Items.Data.Any(i => billing.MapPriceIdToTier(i.Price.Id) == org.PlanTier && (offer.PerUnit || i.Quantity == 1)))
            throw AgencyUsagePricing.Unavailable();
        if (offer.PerUnit && current.Metadata?.GetValueOrDefault(AgencyUsagePricing.MetadataKey) != AgencyUsagePricing.Version)
            throw AgencyUsagePricing.Unavailable();
        if (CommercialSignup.Read(org.CommercialSignupJson) is { } selection &&
            current.Metadata?.GetValueOrDefault("commercialConfiguration") != selection.Fingerprint)
            throw AgencyUsagePricing.Unavailable();
        var updated = await service.UpdateAsync(current.Id, new SubscriptionUpdateOptions
        {
            Items = lines.Select(l => new SubscriptionItemOptions { Price = l.Price, Quantity = offer.PerUnit ? null : 1 }).ToList(),
            ProrationBehavior = "always_invoice",
            PaymentBehavior = "pending_if_incomplete",
            Expand = ["latest_invoice"],
        }, new RequestOptions { IdempotencyKey = $"fiscal:{offer.Version}:{current.LatestInvoiceId}" }, ct);
        return updated.PendingUpdate is null ? null : updated.LatestInvoice?.HostedInvoiceUrl ?? throw AgencyUsagePricing.Unavailable();
    }
}
