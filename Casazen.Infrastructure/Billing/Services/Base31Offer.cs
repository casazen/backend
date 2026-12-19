using Casazen.Core.Billing.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.External.Sdi;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Services;

public static class Base31Offer
{
    public const string StripeCurrency = "eur";

    // A rollout must not change the tax behavior of the previous catalog.
    internal static bool PricesIncludeVat(IConfiguration config) =>
        config.GetValue<bool?>("Billing:Base31:PricesIncludeVat") ?? config.GetValue<bool>("Billing:PricesIncludeVat");

    public static decimal Monthly(string code) => code switch
    {
        "host" => 12m,
        "extra-home" => 4m,
        "agency" => 14m,
        CommercialAddon.Ai => 9m,
        CommercialAddon.Sdi => 16.90m,
        "ai-topup" => 3m,
        "sdi-topup" => 12.90m,
        DesignPartner.AiPackage => 24m,
        DesignPartner.SdiPackage => 64.50m,
        _ => throw new ArgumentOutOfRangeException(nameof(code))
    };

    internal static string? TopUpPrice(IConfiguration config, string code)
    {
        if (code is not ("ai-topup" or "sdi-topup") || !config.GetValue<bool>("Features:Base31Checkout") ||
            PricesIncludeVat(config) || string.IsNullOrWhiteSpace(config["Stripe:SecretKey"]))
            return null;
        var prices = config.GetSection("Billing:Base31:Prices");
        var id = CommercialPricing.Valid(prices[code]);
        return id is not null && BillingPrices.IsPriceId(id) && BillingPrices.TierOf(config, id) is null &&
            !prices.GetChildren().Any(p => !p.Key.Equals(code, StringComparison.OrdinalIgnoreCase) && p.Value?.Trim() == id) ? id : null;
    }

    internal static bool ValidTopUpPrice(Stripe.Price price, string code) => price is
    {
        Active: true, Currency: StripeCurrency, Type: "one_time", TaxBehavior: "exclusive", BillingScheme: "per_unit",
        TransformQuantity: null, CustomUnitAmount: null, Recurring: null
    } && price.UnitAmountDecimal == Monthly(code) * 100;

    public static bool Enabled(IConfiguration config, string code) => code switch
    {
        DesignPartner.AiPackage => config.GetValue<bool>("Features:DesignPartnerProgram") && Enabled(config, CommercialAddon.Ai),
        DesignPartner.SdiPackage => config.GetValue<bool>("Features:DesignPartnerProgram") && Enabled(config, CommercialAddon.Sdi),
        CommercialAddon.Ai => config.GetValue<bool>("Features:AiTokenCredit") && CommercialPricing.IsEnabled(config, code),
        CommercialAddon.Sdi => config.GetValue<bool>("Features:SdiSubmission") && config.GetValue<bool>("Features:SdiQuota31") && CommercialPricing.IsEnabled(config, code)
            && config["Sdi:Quota:IndexKey"]?.Trim().Length >= 32
            && config.GetSection(SdiProviderOptions.SectionName).Get<SdiProviderOptions>() is { IsConfigured: true, HasUsableWebhookSecret: true },
        "social" => config.GetValue<bool>("Features:CrmMarketing") && config.GetValue<bool>("Features:MarketingContentStudio")
            && config.GetValue<bool>("Features:MarketingSocialPublishing"),
        _ => CommercialPricing.IsEnabled(config, code)
    };

    public static bool Purchasable(IConfiguration config, string code) =>
        config.GetValue<bool>("Features:Base31Checkout") && !PricesIncludeVat(config) &&
        !CommercialPricing.SeparateFiscalModule(config, code) && Enabled(config, code) && Base31StripePricing.PriceId(config, code) is not null;

    public static bool SameProfile(CommercialSignup? saved, CommercialSignup? requested) =>
        saved is { Catalog: CommercialCatalogs.Base31 } && requested is { Catalog: CommercialCatalogs.Base31 } &&
        saved.Profile == requested.Profile && saved.PlanTier == requested.PlanTier &&
        saved.RentalType == requested.RentalType && saved.AgencyName == requested.AgencyName;

    public static bool CanSell(IConfiguration config, CommercialSignup selection) =>
        selection.Validate(CommercialCatalogs.Base31) is null &&
        (selection.PartnerCode is null || config.GetValue<bool>("Features:DesignPartnerProgram")) &&
        Base31StripePricing.Lines(selection).All(line => Purchasable(config, line.Code));

    public static decimal Total(CommercialSignup selection) =>
        Base31StripePricing.Lines(selection).Sum(line => line.Quantity * Monthly(line.Code));

    public static decimal DiscountedTotal(CommercialSignup selection) =>
        selection.PartnerCode is null ? Total(selection) :
            Base31StripePricing.Lines(selection).Sum(line => DesignPartner.Discounted(line.Quantity * Monthly(line.Code)));
}
