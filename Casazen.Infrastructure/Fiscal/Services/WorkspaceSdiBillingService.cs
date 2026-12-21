using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Fiscal;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Stripe;
using SessionService = Stripe.Checkout.SessionService;

namespace Casazen.Infrastructure.Services;

public sealed record WorkspaceSdiPlan(string Code, decimal MonthlyPrice, int MonthlyDocuments, bool Available);

public sealed record WorkspaceSdiOffer(bool Active, bool Available, bool Sandbox, Guid? IssuerProfileId,
    int MonthlyDocuments, int TopUpDocuments, decimal MonthlyPrice, decimal TopUpPrice,
    int ExtraDocuments, string Version, string? Reason, IReadOnlyList<WorkspaceSdiPlan>? Plans = null,
    string? ActivePlan = null);

public sealed partial class WorkspaceSdiAccess
{
    // Use the exact issuer eligibility rules used for provider registration, including managed owners.
    internal async Task<WorkspaceBillingIdentity?> ResolveBillingIdentityAsync(Guid orgId, Guid? profileId, CancellationToken ct)
    {
        if (await OrganizationAsync(orgId, ct) is not { } org) return null;
        var profiles = Profiles(orgId);
        var profile = profileId is { } id
            ? await profiles.SingleOrDefaultAsync(p => p.Id == id, ct)
            : await profiles.OfOrganizations().SingleOrDefaultAsync(ct);
        if (profile == null || Vat(org, profile) is not { } vat) return null;
        return new(org, profile.Id, VatHash(vat), !profile.HasOwnTaxIds);
    }

    internal async Task<bool> IsSaleAvailableAsync(WorkspaceBillingIdentity identity, CancellationToken ct)
    {
        if (!Open(await Account.AsNoTracking().SingleOrDefaultAsync(ct))) return false;
        var setup = await platform.GetAsync(ct);
        if (!setup.IssuerReady || PlatformInvoiceXml.IssuerVat(setup.Settings.VatNumber) is not { } platformVat ||
            VatHash(platformVat) == identity.Hash) return false;

        // A seller may have only one provider connection. Never disclose another tenant's identity.
        var orgId = identity.Org.Id;
        if (await Registrations.AnyAsync(p => p.VatHash == identity.Hash &&
            (p.OrgId != orgId || p.IssuerProfileId != identity.ProfileId), ct)) return false;
        var validSince = Now.AddDays(-1); // Stripe Checkout's default session lifetime
        return !await Purchases.AnyAsync(p => p.Kind == "subscription" && p.VatHash == identity.Hash &&
            (p.OrgId != orgId || p.IssuerProfileId != identity.ProfileId) &&
            (p.Status == "active" || p.Status == "processing" || p.Status == "past_due" ||
             p.Status == "open" && p.CreatedAt >= validSince), ct);
    }
}

internal sealed record WorkspaceBillingIdentity(Org Org, Guid ProfileId, string Hash, bool Primary);

public sealed partial class WorkspaceSdiBillingService(
    AppDbContext db, IConfiguration config, IStripeBillingService billing, IBillingEntryGate gate,
    PublicSiteLinks links, WorkspaceSdiAccess access, TimeProvider clock, IStripeClient? stripe = null)
{
    internal const string OrderKey = "workspaceSdiOrder";
    private const string Monthly = "subscription";
    private const string TopUp = "topup";
    private const string Business = "business";
    private const string Pro = "pro";
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private IStripeClient Client => stripe ?? new StripeClient(config["Stripe:SecretKey"]);
    private bool StripeModeMatches(bool sandbox) => StripeKeyModes.Of(config["Stripe:SecretKey"])
        == (sandbox ? StripeKeyMode.Test : StripeKeyMode.Live);

    // Explicit org predicates also cover suppliers whose login has another host workspace.
    private IQueryable<WorkspaceSdiPurchase> Orders => db.WorkspaceSdiPurchases.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
    private IQueryable<WorkspaceSdiPurchase> Purchases(Guid orgId, Guid issuerProfileId, string hash, bool sandbox) =>
        Orders.Where(p => p.OrgId == orgId && p.IssuerProfileId == issuerProfileId && p.Sandbox == sandbox && p.VatHash == hash);

    private bool Subscribed(Org org) => org.OrgType == OrgType.Supplier || CommercialEntitlements.Resolve(org, config).Active;

    public async Task<bool> IsActiveAsync(Guid orgId, Guid issuerProfileId, CancellationToken ct) =>
        await access.ResolveBillingIdentityAsync(orgId, issuerProfileId, ct) is { } scope && await ActiveAsync(scope, ct);

    public async Task<bool> IsPrimaryActiveAsync(Guid orgId, CancellationToken ct) =>
        await access.ResolveBillingIdentityAsync(orgId, null, ct) is { } scope && await ActiveAsync(scope, ct);

    private async Task<bool> ActiveAsync(WorkspaceBillingIdentity scope, CancellationToken ct)
    {
        if (!Subscribed(scope.Org)) return false;
        if (scope.Primary && FiscalAddonService.Active(scope.Org, config)) return true;
        return await CurrentSubscriptionAsync(scope, ct) != null;
    }

    private Task<WorkspaceSdiPurchase?> CurrentSubscriptionAsync(WorkspaceBillingIdentity scope, CancellationToken ct)
    {
        var now = Now;
        var supplier = scope.Org.OrgType == OrgType.Supplier;
        return Purchases(scope.Org.Id, scope.ProfileId, scope.Hash, access.Sandbox).AsNoTracking()
            .Where(p => p.Kind == Monthly && p.SubscriptionId != null && p.PaidAt != null && p.Status == "active"
                && p.CurrentPeriodEnd > now && p.CustomerId == scope.Org.StripeCustomerId &&
                (p.Plan == null || supplier && (p.Plan == Business || p.Plan == Pro)))
            .OrderByDescending(p => p.PaidAt).FirstOrDefaultAsync(ct);
    }

    // For navigation and broad commercial gates only. The actual send always checks its own issuer.
    public async Task<CommercialEntitlements> WithSdiAsync(CommercialEntitlements current, Guid orgId, CancellationToken ct)
    {
        if (!current.Active || current.Modules.Contains(CommercialAddon.Sdi) ||
            !current.Modules.Contains(CommercialAddon.Fiscal) || !CommercialPricing.SeparateSdi(config)) return current;
        var now = Now;
        var candidates = await Orders.AsNoTracking().Where(p => p.OrgId == orgId && p.Sandbox == access.Sandbox &&
                p.Kind == Monthly && p.SubscriptionId != null && p.Status == "active" && p.PaidAt != null && p.CurrentPeriodEnd > now)
            .Select(p => p.IssuerProfileId).Distinct().ToListAsync(ct);
        foreach (var profileId in candidates)
            if (await IsActiveAsync(orgId, profileId, ct))
                return current with { Modules = [.. current.Modules, CommercialAddon.Sdi] };
        return current;
    }

    public async Task<int> ExtrasAsync(Guid orgId, Guid issuerProfileId, CancellationToken ct)
    {
        if (await access.ResolveBillingIdentityAsync(orgId, issuerProfileId, ct) is not { } scope) return 0;
        var day = clock.TodayInRomeAsDateOnly();
        var month = new DateOnly(day.Year, day.Month, 1);
        var start = RomeCalendar.StartOfDayUtc(month);
        var end = RomeCalendar.StartOfDayUtc(month.AddMonths(1));
        return await Purchases(orgId, issuerProfileId, scope.Hash, access.Sandbox)
            .Where(p => p.Kind == TopUp && p.Status == "paid" && p.PaidAt >= start && p.PaidAt < end
                && p.CustomerId == scope.Org.StripeCustomerId && p.PaymentIntentId != null)
            .SumAsync(p => p.Documents, ct);
    }

    public async Task<WorkspaceSdiOffer> OfferAsync(Guid orgId, OrgType type, Guid? profileId, CancellationToken ct)
    {
        return await OfferAsync(orgId, type, await access.ResolveBillingIdentityAsync(orgId, profileId, ct), await access.GetSettingsAsync(ct), ct);
    }

    private async Task<WorkspaceSdiOffer> OfferAsync(Guid orgId, OrgType type, WorkspaceBillingIdentity? scope, WorkspaceSdiSettings settings, CancellationToken ct)
    {
        var supplier = type == OrgType.Supplier;
        WorkspaceSdiPurchase? current = null;
        var included = supplier && scope is { Primary: true } ? FiscalAddonService.SupplierLimit(scope.Org) : 0;
        var bundle = supplier && scope != null && included > 0 ? SupplierPlans.For(scope.Org) : null;
        WorkspaceSdiPlan[]? plans = supplier && included == 0 ?
        [
            new(Business, settings.SupplierBusinessPrice, settings.SupplierBusinessDocuments, false),
            new(Pro, settings.SupplierProPrice, settings.SupplierProDocuments, false),
        ] : null;
        WorkspaceSdiOffer Quote(bool active, string? reason = null, int extras = 0, string version = "")
        {
            var first = plans?.FirstOrDefault(p => p.Available) ?? plans?.FirstOrDefault();
            return new(active, reason == null, settings.Sandbox, scope?.ProfileId,
                current?.Documents ?? first?.MonthlyDocuments ?? (supplier ? included : settings.MonthlyDocuments), settings.TopUpDocuments,
                current?.UnitAmount / 100m ?? first?.MonthlyPrice ?? (supplier ? 0m : settings.MonthlyPrice), settings.TopUpPrice, extras,
                version, reason, plans, current?.Plan ?? (bundle?.Business == true ? bundle.Plan.ToLowerInvariant() : null));
        }

        if (scope == null || scope.Org.OrgType != type) return Quote(false, "issuer_required");
        if (!Subscribed(scope.Org)) return Quote(false, "subscription_required");
        current = await CurrentSubscriptionAsync(scope, ct);
        var active = current != null || scope.Primary && FiscalAddonService.Active(scope.Org, config);
        // A paid Smart subscriber changes plan in the existing subscription, never with a second subscription.
        if (supplier && !active && BillingSubscriptionPolicy.BlocksNewCheckout(scope.Org))
            return Quote(false, "supplier_plan_required");
        var extras = active ? await ExtrasAsync(orgId, scope.ProfileId, ct) : 0;
        if (!StripeModeMatches(settings.Sandbox) || !links.IsConfigured || !await access.IsSaleAvailableAsync(scope, ct))
            return Quote(active, "configuration_missing", extras);
        try { await gate.AssertCanChargeAsync(ct); }
        catch (BillingGateClosedException) { return Quote(active, "configuration_missing", extras); }
        if (!scope.Primary && FiscalAddonService.Active(scope.Org, config) &&
            PlatformInvoiceXml.IssuerVat(scope.Org.PartitaIvaNumber) is { } primary && WorkspaceSdiAccess.VatHash(primary) == scope.Hash)
            return Quote(false, "already_subscribed");

        var related = Orders.AsNoTracking().Where(p => p.OrgId == orgId && p.Sandbox == settings.Sandbox
            && (supplier || p.IssuerProfileId == scope.ProfileId || p.VatHash == scope.Hash));
        if (!active && await related.AnyAsync(p => p.Kind == Monthly && p.Status != "expired" && p.Status != "canceled"
            && p.Status != "incomplete_expired" && p.Status != "open", ct))
            return Quote(false, "already_subscribed");
        var kind = active ? TopUp : Monthly;
        if (await related.AnyAsync(p => p.Kind == kind && (p.Status == "processing" ||
            p.Status == "open" && (p.VatHash != scope.Hash || p.IssuerProfileId != scope.ProfileId)), ct))
            return Quote(active, "payment_pending", extras);
        var count = await related.CountAsync(p => p.Kind == kind && p.Status != "open", ct);
        var signature = FormattableString.Invariant(
            $"{orgId:N}|{scope.ProfileId:N}|{scope.Hash}|{settings.Sandbox}|{kind}|{count}");
        if (!active && plans != null)
        {
            for (var i = 0; i < plans.Length; i++)
            {
                var plan = plans[i];
                var priceId = SupplierPriceId(settings, plan.Code);
                var available = plan.MonthlyDocuments > 0 &&
                    await SellablePriceAsync(settings, priceId, plan.MonthlyPrice, Monthly, ct);
                plans[i] = plan with { Available = available };
                signature += FormattableString.Invariant(
                    $"|{plan.Code}|{priceId}|{plan.MonthlyPrice}|{plan.MonthlyDocuments}|{available}");
            }
            if (!plans.Any(p => p.Available)) return Quote(false, "price_unavailable");
        }
        else
        {
            var key = active ? settings.TopUpPriceId : settings.MonthlyPriceId;
            var amount = active ? settings.TopUpPrice : settings.MonthlyPrice;
            if (!await SellablePriceAsync(settings, key, amount, kind, ct))
                return Quote(active, "price_unavailable", extras);
            signature += FormattableString.Invariant($"|{key}|{amount}|{settings.MonthlyDocuments}|{settings.TopUpDocuments}");
        }
        return Quote(active, null, extras, Hash(signature));
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string SupplierPriceId(WorkspaceSdiSettings settings, string plan) => plan switch
    {
        Business => settings.SupplierBusinessPriceId,
        Pro => settings.SupplierProPriceId,
        _ => throw Changed(),
    };

    private Task<bool> SellablePriceAsync(WorkspaceSdiSettings settings, string key, decimal amount, string kind, CancellationToken ct)
    {
        string[] prices = [settings.MonthlyPriceId, settings.TopUpPriceId, settings.SupplierBusinessPriceId, settings.SupplierProPriceId];
        if (CommercialPricing.Valid(key) != key || string.IsNullOrEmpty(key) || amount <= 0 ||
            prices.Count(p => p == key) != 1 || BillingPrices.TierOf(config, key) is not null) return Task.FromResult(false);
        return ValidPriceAsync(key, amount, kind, settings.Sandbox, ct);
    }

    private async Task<bool> ValidPriceAsync(string key, decimal amount, string kind, bool sandbox, CancellationToken ct)
    {
        try
        {
            var price = await new PriceService(Client).GetAsync(key, cancellationToken: ct);
            return price.Id == key && price.Active && MatchesPrice(price, kind, amount * 100, sandbox);
        }
        catch (StripeException) { return false; }
    }

    internal static bool MatchesPrice(Price price, string kind, decimal cents, bool sandbox) =>
        price.Livemode != sandbox && price.Currency == "eur" && price.TaxBehavior == "exclusive"
        && price.BillingScheme == "per_unit" && price.TransformQuantity == null && price.CustomUnitAmount == null
        && price.UnitAmountDecimal == cents && cents > 0 && cents == decimal.Truncate(cents)
        && (kind == Monthly
            ? price.Type == "recurring" && price.Recurring is { Interval: "month", IntervalCount: 1, UsageType: "licensed" }
            : kind == TopUp && price.Type == "one_time" && price.Recurring == null);

    public async Task<string> SupplierPortalAsync(Guid orgId, CancellationToken ct)
    {
        // Keep cancellation and payment updates reachable even when new sales are disabled.
        var org = await db.Orgs.AsNoTracking().SingleOrDefaultAsync(o => o.Id == orgId && o.IsActive && o.OrgType == OrgType.Supplier, ct);
        if (org == null || string.IsNullOrEmpty(org.StripeCustomerId) || !links.IsConfigured || !StripeModeMatches(access.Sandbox))
            throw Changed();
        if (!FiscalAddonService.Active(org, config) && !await Orders.AnyAsync(p => p.OrgId == orgId &&
            p.Sandbox == access.Sandbox && p.CustomerId == org.StripeCustomerId && p.Kind == Monthly &&
            p.SubscriptionId != null && (p.Status == "active" || p.Status == "past_due" || p.Status == "unpaid"), ct))
            throw Changed();
        return await billing.CreatePortalSessionAsync(org, links.SupplierBillingPortalReturn(), ct);
    }

    public async Task<string> StartAsync(Guid orgId, OrgType type, Guid profileId, string kind, string version, CancellationToken ct, string? plan = null)
    {
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.OrgBillingCheckout, orgId.ToString("N")),
            (PostgresAdvisoryLocks.Scope.WorkspaceSdiSettings, access.Sandbox.ToString()),
            (PostgresAdvisoryLocks.Scope.OrgFiscalRegime, orgId.ToString("N")));
        var scope = await access.ResolveBillingIdentityAsync(orgId, profileId, ct) ?? throw Changed();
        var settings = await access.GetSettingsAsync(ct);
        var offer = await OfferAsync(orgId, type, scope, settings, ct);
        if (!offer.Available || offer.Version != version || kind != (offer.Active ? TopUp : Monthly))
            throw Changed();

        var price = offer.Active ? settings.TopUpPriceId : settings.MonthlyPriceId;
        var amount = offer.Active ? settings.TopUpPrice : settings.MonthlyPrice;
        var documents = offer.Active ? settings.TopUpDocuments : settings.MonthlyDocuments;
        if (type == OrgType.Supplier && kind == Monthly)
        {
            var chosen = offer.Plans?.SingleOrDefault(p => p.Code == plan && p.Available) ?? throw Changed();
            price = SupplierPriceId(settings, chosen.Code);
            amount = chosen.MonthlyPrice;
            documents = chosen.MonthlyDocuments;
            version = Hash($"{version}|{chosen.Code}");
        }
        else if (plan != null) throw Changed();

        var org = await db.Orgs.SingleAsync(o => o.Id == orgId, ct);
        await db.Entry(org).ReloadAsync(ct);
        var customer = org.StripeCustomerId = await billing.EnsureCustomerAsync(org, ct);
        var sessions = new SessionService(Client);
        var pending = await Purchases(orgId, profileId, scope.Hash, settings.Sandbox)
            .SingleOrDefaultAsync(p => p.Status == "open" && p.Kind == kind, ct);
        if (pending != null)
        {
            var prior = await sessions.GetAsync(pending.SessionId, cancellationToken: ct);
            if (prior.Status == "open" && prior.Url != null && pending.CustomerId == customer && prior.CustomerId == customer
                && prior.Livemode != settings.Sandbox && Matches(pending, prior.Metadata))
            {
                if (pending.PriceId == price && pending.Plan == plan && pending.Documents == documents &&
                    pending.UnitAmount == amount * 100)
                    return prior.Url;
                prior = await sessions.ExpireAsync(pending.SessionId, cancellationToken: ct);
            }
            if (prior.Status == "expired")
            {
                pending.Status = "expired";
                await db.SaveChangesAsync(ct);
                if (tx is not null) await tx.CommitAsync(ct);
            }
            throw Changed();
        }

        if (type == OrgType.Supplier && kind == Monthly &&
            ((await billing.ListSubscriptionsAsync(customer, ct)).Any(s => BillingSubscriptionPolicy.BlocksNewCheckout(s.Status)) ||
             (await billing.ListOpenCheckoutSessionsAsync(customer, ct)).Any()))
            throw Changed();

        // Stable key across a browser double click, two workers or a lost Stripe reply.
        var order = new WorkspaceSdiPurchase
        {
            Id = new Guid(Convert.FromHexString(version[..32])),
            OrgId = orgId,
            IssuerProfileId = profileId,
            Sandbox = settings.Sandbox,
            VatHash = scope.Hash,
            PriceId = price,
            CustomerId = customer,
            SessionId = "",
            Kind = kind,
            CreatedAt = Now,
            Plan = plan,
            UnitAmount = checked((long)(amount * 100)),
            Documents = documents,
        };
        string Return(bool success) => type == OrgType.Supplier ? links.SupplierFiscalReturn(success) : links.HostSdiReturn(success, profileId);
        var metadata = Metadata(order);
        var options = StripeBillingService.BuildCheckoutSessionOptions(customer, price, Return(true), Return(false), metadata);
        if (kind == TopUp)
        {
            options.Mode = "payment";
            options.SubscriptionData = null;
            options.PaymentIntentData = new() { Metadata = metadata };
            options.InvoiceCreation = StripeBillingService.PlatformChargeInvoice(PlatformInvoiceOrigins.SdiCredit, orgId);
        }
        else
        {
            options.SubscriptionData.Metadata = new Dictionary<string, string>(metadata)
            {
                [PlatformInvoiceOrigins.MetadataKey] = PlatformInvoiceOrigins.SdiModule,
            };
        }
        var session = await sessions.CreateAsync(options, new RequestOptions { IdempotencyKey = $"sdi-{version}" }, ct);
        if (session.Livemode == settings.Sandbox || session.CustomerId != customer || string.IsNullOrEmpty(session.Url))
            throw Changed();
        order.SessionId = session.Id;
        db.WorkspaceSdiPurchases.Add(order);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return session.Url;
    }

    private static DomainConflictException Changed() => new("commercial_quote_changed", "CommercialQuoteChanged");

    internal static Dictionary<string, string> Metadata(WorkspaceSdiPurchase order)
    {
        var metadata = new Dictionary<string, string>
        {
            [OrderKey] = order.Id.ToString("N"),
            ["orgId"] = order.OrgId.ToString(),
            ["issuerProfileId"] = order.IssuerProfileId.ToString("N"),
            ["sdiKind"] = order.Kind,
            ["sdiPrice"] = order.PriceId,
            ["sdiMode"] = order.Sandbox ? "test" : "live",
        };
        if (order.Plan != null)
        {
            metadata["sdiPlan"] = order.Plan;
            metadata["sdiDocuments"] = order.Documents.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return metadata;
    }
}
