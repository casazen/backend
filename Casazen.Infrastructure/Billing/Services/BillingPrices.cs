using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// A retired checkout price can still identify a live subscription during webhook reconciliation.
/// Keep its mapping even when new customers can only purchase the current Base offer.
/// </summary>
public static class BillingPrices
{
    public const string SectionName = "Billing:Prices";

    public const string PlanUnavailableCode = "billing_plan_unavailable";

    public const string PlanUnavailableMessageKey = "BillingPlanUnavailable";

    private const string PriceIdPrefix = "price_";

    public static string VariableName(PlanTier tier) => $"Billing__Prices__{tier}";

    public static string? Resolve(IConfiguration configuration, PlanTier tier)
    {
        var value = (configuration[$"Billing:CheckoutPrices:{tier}"] ?? configuration[$"{SectionName}:{tier}"])?.Trim();
        return IsPriceId(value) ? value : null;
    }

    public static PlanTier? TierOf(IConfiguration configuration, string? priceId)
    {
        if (string.IsNullOrWhiteSpace(priceId))
            return null;

        foreach (var entry in PlanCatalog.All)
        {
            if (IsPriceId(priceId) && (string.Equals(Resolve(configuration, entry.Tier), priceId, StringComparison.Ordinal) ||
                string.Equals(configuration[$"{SectionName}:{entry.Tier}"]?.Trim(), priceId, StringComparison.Ordinal) ||
                configuration.GetSection($"Billing:PreviousPrices:{entry.Tier}").GetChildren().Any(previous => previous.Value == priceId)))
                return entry.Tier;
        }

        return AgencyUsagePricing.MatchesPriceId(configuration, AgencyUsagePricing.Base, priceId) ? PlanTier.Agency : null;
    }

    public static IReadOnlyList<string> GetProblems(IConfiguration configuration)
    {
        var problems = new List<string>();
        var base31 = configuration.GetValue<bool>($"Features:{FeatureFlags.Base31Checkout}");
        if (base31) ValidateBase31(configuration, problems);

        var offerPrevious = !base31 || configuration.GetSection("Billing:PreviousOfferSubjects").GetChildren()
            .Any(subject => !string.IsNullOrWhiteSpace(subject.Value));
        var missing = PlanCatalog.All
            .Where(e => e.Tier != PlanTier.Agency)
            .Where(e => offerPrevious || !string.IsNullOrWhiteSpace(configuration[$"Billing:CheckoutPrices:{e.Tier}"]) ||
                !string.IsNullOrWhiteSpace(configuration[$"{SectionName}:{e.Tier}"]))
            .Where(e => Resolve(configuration, e.Tier) is null)
            .Select(e => VariableName(e.Tier))
            .ToList();
        if (missing.Count > 0)
        {
            problems.Add(
                $"missing or invalid Stripe Price id in {string.Join(", ", missing)} (a price_… id of the Stripe mode of " +
                "this environment).");
        }

        var shared = PlanCatalog.All
            .SelectMany(e => new[] { Resolve(configuration, e.Tier), configuration[$"{SectionName}:{e.Tier}"]?.Trim() }
                .Concat(configuration.GetSection($"Billing:PreviousPrices:{e.Tier}").GetChildren().Select(previous => previous.Value))
                .Where(IsPriceId).Distinct(StringComparer.Ordinal).Select(priceId => (e.Tier, PriceId: priceId)))
            .GroupBy(p => p.PriceId, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => string.Join(" and ", g.Select(p => VariableName(p.Tier))));
        problems.AddRange(shared.Select(tiers => $"{tiers} have the same Stripe Price id: every plan needs its own price."));

        return problems;
    }

    private static void ValidateBase31(IConfiguration configuration, List<string> problems)
    {
        if (Base31Offer.PricesIncludeVat(configuration))
            problems.Add("Set Billing__Base31__PricesIncludeVat to false for Base 3.6 when Billing__PricesIncludeVat is true.");
        var required = new[] { Base31StripePricing.Host, Base31StripePricing.ExtraHome, Base31StripePricing.Agency };
        var optional = new[] { CommercialAddon.Ai, CommercialAddon.Sdi, "ai-topup", "sdi-topup" };
        var prices = configuration.GetSection("Billing:Base31:Prices");
        foreach (var code in required.Concat(optional.Where(code => !string.IsNullOrWhiteSpace(prices[code]))))
        {
            var price = code is "ai-topup" or "sdi-topup"
                ? Base31Offer.TopUpPrice(configuration, code)
                : Base31StripePricing.PriceId(configuration, code);
            if (price is null)
                problems.Add($"Missing, invalid or ambiguous Stripe Price id in Billing__Base31__Prices__{code}.");
        }
    }

    internal static bool IsPriceId(string? value) =>
        !string.IsNullOrEmpty(value)
        && value.StartsWith(PriceIdPrefix, StringComparison.Ordinal)
        && value.Length > PriceIdPrefix.Length
        && !value.Contains("PLACEHOLDER", StringComparison.OrdinalIgnoreCase)
        && !value.Contains("YOUR_", StringComparison.OrdinalIgnoreCase)
        && !value.Contains("...", StringComparison.Ordinal)
        && !value.Contains('…')
        && !value.Any(char.IsWhiteSpace);
}
