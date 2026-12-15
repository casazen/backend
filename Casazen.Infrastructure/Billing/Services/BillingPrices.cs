using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// Stripe Price ids of the plans (PL-11, A1-31): one per tier of <see cref="PlanCatalog"/>, read from
/// <c>Billing:Prices:&lt;Tier&gt;</c> (Railway <c>Billing__Prices__Starter</c>, <c>__Pro</c>, <c>__Scale</c>). Every
/// environment has its own ids (test mode on Staging, live mode on Production) and no id is written in code or in
/// <c>appsettings.json</c>. A tier without a valid id cannot be bought: <c>GET /api/billing/plans</c> reports it as not
/// purchasable and the checkout answers 422 <see cref="PlanUnavailableCode"/>. In Production, once the Stripe secret key
/// is set, a missing id stops the startup instead (<c>Casazen.Web.Configuration.BillingConfiguration</c>). Context:
/// <c>docs/documentazione-tecnica.md#9-pagamenti-fiscalità-e-abbonamenti</c>.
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

        var missing = PlanCatalog.All
            .Where(e => e.Tier != PlanTier.Agency)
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
