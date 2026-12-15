using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Stripe;

namespace Casazen.Infrastructure.Services;

public sealed record SupplierPlanState(string Plan, bool Ai, bool Smart, bool Business, int SdiLimit, bool CanCheckout, bool CanManage);

public sealed class SupplierPlanService(AppDbContext db, IConfiguration config, IStripeBillingService billing,
    IBillingEntryGate gate, PublicSiteLinks links, WorkspaceSdiAccess? workspace = null, TimeProvider? clock = null)
{
    private const string Marker = "supplier-v1";
    private const string Root = "Billing:SupplierPlans:";
    private static string? PriceId(IConfiguration config, SupplierPlan p) =>
        CommercialPricing.Valid(config[Root + p.Plan + (p.Ai ? "Ai" : "")]);

    private static bool ValidPrice(Price? price, SupplierPlan plan) =>
        price is
        {
            Active: true, Currency: SupplierPlans.StripeCurrency, BillingScheme: "per_unit", TaxBehavior: "exclusive",
            Recurring: { Interval: "month", IntervalCount: 1, UsageType: "licensed" }
        } &&
        price.UnitAmountDecimal == plan.MonthlyCents;

    // One licensed price per combination keeps upgrades and AI opt-out available in the Stripe portal.
    internal static bool Apply(Org org, Subscription sub, IConfiguration config)
    {
        if (org.OrgType != OrgType.Supplier || string.IsNullOrEmpty(org.StripeCustomerId) || sub.CustomerId != org.StripeCustomerId ||
            org.SubscriptionStatus != SubscriptionStatus.Active || org.SubscriptionId != sub.Id ||
            sub.Metadata?.GetValueOrDefault("supplierOffer") != Marker ||
            sub.Metadata.GetValueOrDefault("orgId") != org.Id.ToString() ||
            sub.Items is not { HasMore: false, Data: [{ Quantity: 1, Price: { Id: { Length: > 0 } id } price }] })
            return false;
        var matches = SupplierPlans.Offers.Where(p => PriceId(config, p) == id).ToArray();
        if (matches.Length != 1 || !ValidPrice(price, matches[0])) return false;
        var offer = matches[0];
        org.CommercialPaymentConfirmed = true;
        org.CommercialPaidAddonsJson = JsonSerializer.Serialize(offer.Ai ? new[] { offer.Code, "supplier_ai" } : new[] { offer.Code });
        return true;
    }

    private bool StripeModeMatches => workspace != null && StripeKeyModes.Of(config["Stripe:SecretKey"])
        == (workspace.Sandbox ? StripeKeyMode.Test : StripeKeyMode.Live);

    // Check issuer subscriptions purchased before the unified plans, including an unfinished checkout.
    private Task<bool> LegacyAsync(Org org, CancellationToken ct)
    {
        if (workspace == null || string.IsNullOrEmpty(org.StripeCustomerId)) return Task.FromResult(false);
        var since = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime.AddDays(-1);
        var sandbox = workspace.Sandbox;
        return db.WorkspaceSdiPurchases.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AnyAsync(p =>
            p.OrgId == org.Id && p.Sandbox == sandbox && p.CustomerId == org.StripeCustomerId &&
            p.Kind == "subscription" && (p.Status == "active" || p.Status == "processing" || p.Status == "past_due" ||
            p.Status == "unpaid" || p.Status == "open" && p.CreatedAt >= since), ct);
    }

    private bool Ready => StripeModeMatches && links.IsConfigured && config.GetValue<bool>(Root + "Enabled") &&
        !string.IsNullOrWhiteSpace(config["Stripe:SecretKey"]) &&
        SupplierPlans.Offers.Select(p => PriceId(config, p)).OfType<string>().Distinct().Count() == SupplierPlans.Offers.Count;
    private string? Portal => config[Root + "PortalConfigurationId"] is { } id && id.StartsWith("bpc_", StringComparison.Ordinal) ? id : null;
    private IQueryable<Org> Active(Guid id) => db.Orgs.Where(o => o.Id == id && o.OrgType == OrgType.Supplier && o.IsActive);

    public async Task<SupplierPlanState?> GetAsync(Guid id, CancellationToken ct)
    {
        var org = await Active(id).AsNoTracking().SingleOrDefaultAsync(ct);
        if (org == null) return null;
        var p = SupplierPlans.For(org);
        var subscribed = BillingSubscriptionPolicy.BlocksNewCheckout(org) || await LegacyAsync(org, ct);
        return new(p.Plan, p.Ai, p.Smart, p.Business, p.SdiLimit, Ready && !subscribed && StripeModeMatches && Portal != null,
            subscribed && StripeModeMatches && Portal != null && links.IsConfigured && !string.IsNullOrEmpty(org.StripeCustomerId));
    }

    public async Task<string> CheckoutAsync(Guid id, string plan, bool ai, Guid request, CancellationToken ct)
    {
        if (request == Guid.Empty || !StripeModeMatches || !links.IsConfigured || Portal == null) throw AgencyUsagePricing.Unavailable();
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.OrgBillingCheckout, id.ToString("N")));
        var org = await Active(id).SingleOrDefaultAsync(ct) ?? throw AgencyUsagePricing.Unavailable();
        await db.Entry(org).ReloadAsync(ct);
        if (!org.IsActive || org.OrgType != OrgType.Supplier) throw AgencyUsagePricing.Unavailable();
        var home = links.SupplierSettings() + "?tab=piano";
        var client = new StripeClient(config["Stripe:SecretKey"]);
        if (BillingSubscriptionPolicy.BlocksNewCheckout(org) || await LegacyAsync(org, ct))
        {
            if (string.IsNullOrWhiteSpace(org.StripeCustomerId)) throw AgencyUsagePricing.Unavailable();
            var portal = await new Stripe.BillingPortal.SessionService(client).CreateAsync(new()
            {
                Customer = org.StripeCustomerId,
                ReturnUrl = home,
                Configuration = Portal
            }, cancellationToken: ct);
            return portal.Url ?? throw AgencyUsagePricing.Unavailable();
        }
        var offer = SupplierPlans.Offers.SingleOrDefault(p => p.Plan == plan && p.Ai == ai);
        if (!Ready || offer == null || PriceId(config, offer) is not { } price) throw AgencyUsagePricing.Unavailable();
        if (offer.Ai && !config.GetValue<bool>("Features:AiTokenCredit")) throw AgencyUsagePricing.Unavailable();
        if (offer.Business && (workspace == null ||
            await workspace.ResolveBillingIdentityAsync(org.Id, null, ct) is not { Primary: true } issuer ||
            !await workspace.IsSaleAvailableAsync(issuer, ct))) throw AgencyUsagePricing.Unavailable();
        await gate.AssertCanChargeAsync(ct);
        if (!ValidPrice(await new PriceService(client).GetAsync(price, cancellationToken: ct), offer))
            throw AgencyUsagePricing.Unavailable();
        var customer = org.StripeCustomerId = await billing.EnsureCustomerAsync(org, ct);
        await db.SaveChangesAsync(ct);
        if ((await billing.ListSubscriptionsAsync(customer, ct)).Any(s => BillingSubscriptionPolicy.BlocksNewCheckout(s.Status)))
            throw AgencyUsagePricing.Unavailable();
        var key = Marker + ":" + price;
        var success = home + "&plan_checkout=success";
        var open = await billing.ListOpenCheckoutSessionsAsync(customer, ct);
        if (open.Any(s => s.ConfigurationKey != key || s.ReturnUrl != success)) throw AgencyUsagePricing.Unavailable();
        var url = open.FirstOrDefault()?.Url;
        if (url == null)
        {
            var options = StripeBillingService.BuildCheckoutSessionOptions(customer, price, success, home + "&plan_checkout=cancel",
                new() { ["orgId"] = id.ToString(), ["supplierOffer"] = Marker, ["commercialConfiguration"] = key });
            var session = await new Stripe.Checkout.SessionService(client).CreateAsync(options,
                new RequestOptions { IdempotencyKey = $"supplier-plan:{id:N}:{request:N}" }, ct);
            url = session.Url ?? throw AgencyUsagePricing.Unavailable();
        }
        if (tx != null) await tx.CommitAsync(ct);
        return url;
    }
}
