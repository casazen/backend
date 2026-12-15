using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController, Route("api/billing/commercial-catalog"), Authorize]
public sealed class CommercialCatalogController(IConfiguration configuration) : ControllerBase
{
    [HttpGet]
    public IActionResult Get([FromQuery] int catalog = CommercialCatalogs.Current) => Ok(CommercialAddon.For(catalog)
        .Where(a => !CommercialPricing.SeparateFiscalModule(configuration, a.Code))
        .Where(a => !CommercialAddon.IsNative(a.Code, catalog) || CommercialPricing.IsEnabled(configuration, a.Code))
        .Select(a => Offer(a, catalog)));

    private object Offer(CommercialAddon addon, int catalog)
    {
        var code = addon.Code;
        if (catalog == CommercialCatalogs.Base31)
        {
            var included = CommercialPricing.IsIncluded(PlanTier.Starter, code, catalog);
            var active = Base31Offer.Enabled(configuration, code);
            var available = !included && Base31Offer.Purchasable(configuration, code);
            decimal? amount = included ? null : Base31Offer.Monthly(code);
            return new
            {
                addon.Code,
                addon.Context,
                AgencyIncluded = included,
                AgencyPurchasable = included ? active : available,
                AgencyPriceMonthly = amount,
                PriceMonthly = amount,
                Currency = "EUR",
                Purchasable = available,
                IncludedInPlans = included && active ? new[] { "Starter", "Agency" } : [],
                Requires = Array.Empty<string>(),
                IncludedMonthlySends = code == CommercialAddon.Sdi ? 50 : (int?)null,
            };
        }
        var native = CommercialAddon.IsNative(code, catalog);
        var enabled = CommercialPricing.IsEnabled(configuration, code);
        var owner = CommercialPricing.Offer(configuration, code, PlanTier.Pro);
        return new
        {
            addon.Code,
            addon.Context,
            AgencyIncluded = CommercialPricing.IsIncluded(PlanTier.Agency, code, catalog),
            AgencyPurchasable = AgencyUsagePricing.Available(configuration, code, catalog),
            AgencyPriceMonthly = native ? null : AgencyUsagePricing.AddonAmount(configuration, code),
            PriceMonthly = native ? null : configuration.GetValue<decimal?>($"Billing:Addons:{code}:PriceMonthly"),
            PricePerPropertyMonthly = native ? null : configuration.GetValue<decimal?>($"Billing:Addons:{code}:PricePerPropertyMonthly"),
            OwnerOffer = new
            {
                PriceMonthly = native ? null : owner.GetValue<decimal?>("PriceMonthly"),
                PricePerPropertyMonthly = native ? null : owner.GetValue<decimal?>("PricePerPropertyMonthly"),
                Purchasable = !native && enabled && CommercialPricing.Price(configuration, code, PlanTier.Pro) is not null,
            },
            IncludedInPlans = PlanCatalog.All.Where(plan => enabled && plan.Tier != PlanTier.Agency && CommercialPricing.IsIncluded(plan.Tier, code, catalog))
                .Select(plan => plan.Tier.ToString()),
            Requires = code == CommercialAddon.Sdi ? new[] { CommercialAddon.Fiscal } : [],
            IncludedMonthlySends = code == CommercialAddon.Sdi ? SdiSendUsage.IncludedMonthlySends(configuration) : (int?)null,
            Currency = "EUR",
            Purchasable = !native && CommercialPricing.IsAvailable(configuration, code),
        };
    }
}
