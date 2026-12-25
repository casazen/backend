using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Services;

public static class CommercialPricing
{
    // Existing subscriptions keep their catalog. New SDI contracts are bought per issuer in Settings.
    public static bool SeparateSdi(IConfiguration configuration) => configuration.GetValue<bool>("Features:SdiChannelChoice");
    public static bool SeparateFiscalModule(IConfiguration configuration, string code) =>
        code is CommercialAddon.Fiscal or CommercialAddon.Sdi && SeparateSdi(configuration);

    public static bool IsIncluded(PlanTier tier, string code, int catalog = CommercialCatalogs.Current) =>
        catalog == CommercialCatalogs.Base31
            ? tier is PlanTier.Starter or PlanTier.Agency && code is CommercialAddon.Identification or "direct-booking" or
                "compliance" or "operations" or CommercialAddon.Channels or CommercialAddon.Fiscal or CommercialAddon.Pricing
            : tier switch
            {
                PlanTier.Agency => AgencyUsagePricing.IncludedFor(catalog).Contains(code),
                PlanTier.Starter => CommercialAddon.IsNative(code, catalog),
                PlanTier.Pro or PlanTier.Scale => CommercialAddon.IsNative(code, catalog) ||
                    code is "direct-booking" or "compliance" or "operations" ||
                    (code == CommercialAddon.Channels && (catalog < CommercialCatalogs.Addons2026 ||
                        (catalog >= CommercialCatalogs.NativeIdentification && tier == PlanTier.Scale))) ||
                    (tier == PlanTier.Scale && code == (catalog >= CommercialCatalogs.Addons2026 ? CommercialAddon.Ai : CommercialAddon.LegacyMessagesAi)),
                _ => false,
            };

    public static bool IsAvailable(IConfiguration configuration, string code, PlanTier? tier = null, int catalog = CommercialCatalogs.Current) =>
        IsEnabled(configuration, code) && (tier.HasValue && IsIncluded(tier.Value, code, catalog) || Price(configuration, code, tier) is not null);

    public static bool IsEnabled(IConfiguration configuration, string code) => code switch
    {
        CommercialAddon.Ai => configuration.GetValue<bool>("Features:Routines") || configuration.GetValue<bool>("Features:MessageAssistant") || configuration.GetValue<bool>("Features:AgentEngine"),
        _ => Flag(code) is not { } flag || configuration.GetValue<bool>($"Features:{flag}"),
    };

    private static string? Flag(string code) => code switch
    {
        CommercialAddon.LegacyAiAgents => "Routines",
        CommercialAddon.Channels => "OctorateConnector",
        CommercialAddon.LegacyMessagesAi => "MessageAssistant",
        CommercialAddon.Fiscal or CommercialAddon.Sdi => "FiscalDocumentIssuance",
        "crm" => "CrmMarketing",
        CommercialAddon.Identification => "CheckInIdentityVerification",
        _ => null,
    };

    public static IConfigurationSection Offer(IConfiguration configuration, string code, PlanTier? tier = null)
    {
        var owner = configuration.GetSection($"Billing:OwnerAddons:{code}");
        return tier is PlanTier.Pro or PlanTier.Scale && owner.Exists() ? owner : configuration.GetSection($"Billing:Addons:{code}");
    }

    public static string? Price(IConfiguration configuration, string code, PlanTier? tier = null) =>
        Valid(Offer(configuration, code, tier)["PriceId"]);

    /// <summary>
    /// The second price of an add-on billed per property on top of its monthly fee (the channel manager, DEC-GEN-89): the
    /// subscription item carries one unit per property of the org.
    /// </summary>
    public static string? PerPropertyPrice(IConfiguration configuration, string code, PlanTier? tier = null) =>
        Valid(Offer(configuration, code, tier)["PerPropertyPriceId"]);

    public static string? Valid(string? raw)
    {
        var value = raw?.Trim();
        return value is not null && value.StartsWith("price_", StringComparison.Ordinal) && value.Length > 6 &&
            !value.Contains("PLACEHOLDER", StringComparison.OrdinalIgnoreCase) && !value.Contains("YOUR_", StringComparison.OrdinalIgnoreCase) && !value.Any(char.IsWhiteSpace) ? value : null;
    }
}
