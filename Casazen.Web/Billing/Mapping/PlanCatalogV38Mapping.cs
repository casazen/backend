using Casazen.Core.Billing.Services;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Infrastructure.Services;
using Casazen.Web.Billing.DTOs;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Billing.Mapping;

public sealed record PlanPresentation(string DisplayName, int MaxProperties, string? Description, BasePlanOfferDto? Offer);

public static class PlanCatalogV38Mapping
{
    public const int Unlimited = -1;

    public static bool Enabled(IFeatureFlags? flags) => flags?.IsEnabled(FeatureFlags.PlanCatalogV38) == true;

    public static PlanPresentation? Present(PlanTier tier, IFeatureFlags? flags, IStringLocalizer? localizer)
    {
        if (!Enabled(flags))
            return null;

        var plan = PlanCatalogV38.For(tier);
        var description = localizer?[plan.DescriptionKey] is { ResourceNotFound: false } text ? text.Value : null;
        return new PlanPresentation(plan.DisplayName, plan.Legacy ? LegacyMaxProperties(tier) : Unlimited, description, Offer(plan));
    }

    private static int LegacyMaxProperties(PlanTier tier)
    {
        var max = Casazen.Core.Services.PlanCatalog.MaxPropertiesFor(tier);
        return max == int.MaxValue ? Unlimited : max;
    }

    // The amounts are those of the Base checkout (Base31Offer), which follow the price list 3.8, excluding VAT.
    private static BasePlanOfferDto Offer(PlanCatalogV38.Plan plan) => plan.Tier switch
    {
        PlanTier.Starter when !plan.Legacy => new(plan.Audience, false, Base31Offer.Monthly("host"), Base31Offer.Monthly("extra-home"), null, "EUR", false),
        PlanTier.Agency => new(plan.Audience, false, null, null, Base31Offer.Monthly("agency"), "EUR", false),
        _ => new(plan.Audience, true, null, null, null, "EUR", false),
    };
}
