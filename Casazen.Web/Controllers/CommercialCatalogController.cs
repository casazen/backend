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
    public IActionResult Get([FromQuery] int catalog = CommercialCatalogs.Current) => Ok(CommercialAddon.For(catalog).Select(a => new
    {
        a.Code,
        a.Context,
        AgencyIncluded = AgencyUsagePricing.Included.Contains(a.Code),
        AgencyPurchasable = AgencyUsagePricing.Available(configuration, a.Code),
        AgencyPriceMonthly = AgencyUsagePricing.AddonAmount(configuration, a.Code),
        PriceMonthly = configuration.GetValue<decimal?>($"Billing:Addons:{a.Code}:PriceMonthly"),
        PricePerPropertyMonthly = configuration.GetValue<decimal?>($"Billing:Addons:{a.Code}:PricePerPropertyMonthly"),
        OwnerOffer = new
        {
            PriceMonthly = CommercialPricing.Offer(configuration, a.Code, PlanTier.Pro).GetValue<decimal?>("PriceMonthly"),
            PricePerPropertyMonthly = CommercialPricing.Offer(configuration, a.Code, PlanTier.Pro).GetValue<decimal?>("PricePerPropertyMonthly"),
            Purchasable = CommercialPricing.IsEnabled(configuration, a.Code) && CommercialPricing.Price(configuration, a.Code, PlanTier.Pro) is not null,
        },
        IncludedInPlans = PlanCatalog.All.Where(plan => plan.Tier != PlanTier.Agency && CommercialPricing.IsIncluded(plan.Tier, a.Code, catalog) && CommercialPricing.IsEnabled(configuration, a.Code))
            .Select(plan => plan.Tier.ToString()),
        Requires = a.Code == CommercialAddon.Sdi ? new[] { CommercialAddon.Fiscal } : [],
        IncludedMonthlySends = a.Code == CommercialAddon.Sdi ? SdiSendUsage.IncludedMonthlySends(configuration) : (int?)null,
        Currency = "EUR",
        Purchasable = CommercialPricing.IsAvailable(configuration, a.Code),
    }));
}
