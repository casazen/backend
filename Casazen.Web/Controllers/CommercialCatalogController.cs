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
        .Where(a => !CommercialAddon.IsNative(a.Code, catalog) || CommercialPricing.IsEnabled(configuration, a.Code))
        .Select(a => Offer(a, catalog)));

    private object Offer(CommercialAddon addon, int catalog)
    {
        var code = addon.Code;
        var vatOffer = SdiSendUsage.Enabled(configuration);
        var sdi = vatOffer && code == CommercialAddon.Sdi;
        var native = CommercialAddon.IsNative(code, catalog) || (vatOffer && code == CommercialAddon.Fiscal);
        var enabled = CommercialPricing.IsEnabled(configuration, code);
        var owner = CommercialPricing.Offer(configuration, code, PlanTier.Pro);
        return new
        {
            addon.Code,
            addon.Context,
            AgencyIncluded = CommercialPricing.IsIncluded(PlanTier.Agency, code, catalog),
            AgencyPurchasable = !sdi && AgencyUsagePricing.Available(configuration, code, catalog),
            AgencyPriceMonthly = native ? null : sdi ? SdiSendUsage.MonthlyPrice : AgencyUsagePricing.AddonAmount(configuration, code),
            PriceMonthly = native ? null : sdi ? SdiSendUsage.MonthlyPrice : configuration.GetValue<decimal?>($"Billing:Addons:{code}:PriceMonthly"),
            PricePerPropertyMonthly = native ? null : configuration.GetValue<decimal?>($"Billing:Addons:{code}:PricePerPropertyMonthly"),
            OwnerOffer = new
            {
                PriceMonthly = native ? null : sdi ? SdiSendUsage.MonthlyPrice : owner.GetValue<decimal?>("PriceMonthly"),
                PricePerPropertyMonthly = native ? null : owner.GetValue<decimal?>("PricePerPropertyMonthly"),
                Purchasable = !native && !sdi && enabled && CommercialPricing.Price(configuration, code, PlanTier.Pro) is not null,
            },
            IncludedInPlans = PlanCatalog.All.Where(plan => enabled && plan.Tier != PlanTier.Agency && (native || CommercialPricing.IsIncluded(plan.Tier, code, catalog)))
                .Select(plan => plan.Tier.ToString()),
            Requires = !sdi && code == CommercialAddon.Sdi ? new[] { CommercialAddon.Fiscal } : [],
            IncludedMonthlySends = code == CommercialAddon.Sdi ? SdiSendUsage.IncludedMonthlySends(configuration) : (int?)null,
            TopUpCents = sdi ? SdiSendUsage.TopUpCents : (int?)null,
            TopUpSize = sdi ? SdiSendUsage.TopUpSize : (int?)null,
            Currency = "EUR",
            Purchasable = !native && !sdi && CommercialPricing.IsAvailable(configuration, code),
        };
    }
}
