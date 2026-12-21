using Casazen.Core.Billing.Services;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Microsoft.Extensions.Configuration;
using Stripe;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;

namespace Casazen.Infrastructure.Services;

public static class Base31StripePricing
{
    public const string Host = "host";
    public const string Agency = "agency";
    public const string ExtraHome = "extra-home";
    internal const string CatalogKey = "commercialCatalog";
    internal const string Version = "4";
    private static readonly string[] Codes = [Host, Agency, ExtraHome, CommercialAddon.Ai, CommercialAddon.Sdi, DesignPartner.AiPackage, DesignPartner.SdiPackage];

    internal static IEnumerable<(string Code, int Quantity)> Lines(CommercialSignup signup)
    {
        if (signup.Profile == Agency)
            yield return (Agency, signup.Rooms);
        else
        {
            yield return (Host, 1);
            if (signup.Rooms > 1) yield return (ExtraHome, signup.Rooms - 1);
        }
        var partner = signup.PartnerCode is not null;
        if (signup.Addons.Contains(CommercialAddon.Ai))
        {
            yield return (CommercialAddon.Ai, 1);
            if (partner) yield return (DesignPartner.AiPackage, 1);
        }
        if (signup.Addons.Contains(CommercialAddon.Sdi))
        {
            yield return (CommercialAddon.Sdi, signup.VatCount);
            if (partner) yield return (DesignPartner.SdiPackage, signup.VatCount);
        }
    }

    public static string? PriceId(IConfiguration config, string code)
    {
        var id = config[$"Billing:Base31:Prices:{code}"]?.Trim();
        return MatchesPriceId(config, code, id) ? id : null;
    }

    public static bool MatchesPriceId(IConfiguration config, string code, string? id)
    {
        if (!BillingPrices.IsPriceId(id) || BillingPrices.TierOf(config, id) is not null) return false;
        // A price cannot identify a purchase if it is also assigned to another module or plan.
        return Codes.Contains(code) && Matches(code) && !Codes.Any(other => other != code && Matches(other));

        bool Matches(string key) =>
            config[$"Billing:Base31:Prices:{key}"]?.Trim() == id ||
            LicensedAddonPrices.Previous(config.GetSection($"Billing:Base31:PreviousPrices:{key}"), id!);
    }

    public static async Task ValidateAsync(IStripeClient client, IConfiguration config, string code, CancellationToken ct)
    {
        var id = PriceId(config, code) ?? throw AgencyUsagePricing.Unavailable();
        Price price;
        try
        {
            price = await new PriceService(client).GetAsync(id, cancellationToken: ct);
        }
        catch (StripeException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.NotFound)
        {
            throw AgencyUsagePricing.Unavailable();
        }
        if (price.Id != id || !price.Active || !MatchesTariff(price, code))
            throw AgencyUsagePricing.Unavailable();
    }

    internal static bool MatchesTariff(Price price, string code) =>
        price is
        {
            Currency: Base31Offer.StripeCurrency, TaxBehavior: "exclusive", BillingScheme: "per_unit", TransformQuantity: null,
            Recurring: { Interval: "month", IntervalCount: 1, UsageType: "licensed" }
        } &&
        price.UnitAmountDecimal == 100 * Base31Offer.Monthly(code);

    internal sealed record Contract(PlanTier Tier, int Properties, SubscriptionItem? Ai, SubscriptionItem? Sdi, bool PartnerPackages = false);

    internal static Contract? Read(IConfiguration config, Org org, Subscription subscription)
    {
        var signup = CommercialSignup.Read(org.CommercialSignupJson);
        if (signup is not { Catalog: CommercialCatalogs.Base31 } || signup.Validate(CommercialCatalogs.Base31) is not null ||
            string.IsNullOrEmpty(org.StripeCustomerId) || subscription.CustomerId != org.StripeCustomerId ||
            subscription.Metadata?.GetValueOrDefault("orgId") != org.Id.ToString() ||
            subscription.Metadata.GetValueOrDefault(CatalogKey) != Version ||
            subscription.Metadata.GetValueOrDefault("commercialConfiguration") != signup.Fingerprint ||
            subscription.Metadata.ContainsKey(AgencyUsagePricing.MetadataKey) ||
            subscription.Items is not { HasMore: false, Data: { Count: > 0 } items })
            return null;

        var lines = new Dictionary<string, SubscriptionItem>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var code = Codes.FirstOrDefault(c => MatchesPriceId(config, c, item.Price?.Id));
            if (code is null || item.Quantity is < 1 or > 10000 || !lines.TryAdd(code, item))
                return null;
        }

        var agency = signup.Profile == Agency;
        if (!lines.TryGetValue(agency ? Agency : Host, out var plan) || lines.ContainsKey(agency ? Host : Agency) ||
            (agency && lines.ContainsKey(ExtraHome)) || (!agency && plan.Quantity != 1))
            return null;

        var properties = plan.Quantity + (lines.GetValueOrDefault(ExtraHome)?.Quantity ?? 0);
        var ai = lines.GetValueOrDefault(CommercialAddon.Ai);
        var sdi = lines.GetValueOrDefault(CommercialAddon.Sdi);
        if (properties > 10000 || ai is { Quantity: not 1 })
            return null;

        // The partner packages exist only with their module, at the same quantity, under the code recorded at checkout.
        var partner = signup.PartnerCode is not null;
        if (subscription.Metadata.GetValueOrDefault(DesignPartner.CodeKey) != signup.PartnerCode ||
            !PackageMatches(DesignPartner.AiPackage, ai) || !PackageMatches(DesignPartner.SdiPackage, sdi))
            return null;
        return new(agency ? PlanTier.Agency : PlanTier.Starter, (int)properties, ai, sdi, partner);

        bool PackageMatches(string package, SubscriptionItem? module)
        {
            var item = lines.GetValueOrDefault(package);
            return partner && module is not null ? item?.Quantity == module.Quantity : item is null;
        }
    }
}

internal static class LicensedAddonPrices
{
    internal static bool Matches(IConfiguration config, string code, PlanTier tier, string? id) =>
        BillingPrices.IsPriceId(id) && (CommercialPricing.Price(config, code, tier) == id ||
            Previous(CommercialPricing.Offer(config, code, tier).GetSection("PreviousPrices"), id!));

    internal static bool Previous(IConfigurationSection section, string id) =>
        section.Value?.Trim() == id || section.GetChildren().Any(previous => previous.Value?.Trim() == id);
}
