using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class FiscalAddonServiceTests
{
    private static readonly IConfiguration Config = new ConfigurationBuilder()
        .AddConfiguration(CommercialTestWorkspace.Configuration)
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Billing:Addons:fiscal:PriceId"] = "price_fiscal",
            ["Billing:Addons:fiscal:PriceMonthly"] = "12",
            ["Billing:Addons:sdi:PriceId"] = "price_sdi",
            ["Billing:Addons:sdi:PriceMonthly"] = "5",
            ["Billing:AgencyUsage:Prices:sdi"] = "price_metered_sdi",
            ["Billing:AgencyUsage:Monthly:sdi"] = "3",
        })
        .Build();

    [Theory]
    [InlineData(true, 3)]
    [InlineData(false, 40)]
    public void AgencyBuysOnlySdi_WhenFiscalIsIncluded(bool metered, int expectedAmount)
    {
        var org = CommercialTestWorkspace.Create(Guid.NewGuid());
        org.PlanTier = PlanTier.Agency;
        org.CommercialRoomAllowance = 8;
        org.SubscriptionId = "sub_agency";
        org.StripeCustomerId = "cus_agency";

        var offer = Assert.IsType<FiscalOffer>(FiscalAddonService.Offer(org, metered, Config));

        Assert.Equal(expectedAmount, offer.PriceMonthly);
        Assert.Equal(metered, offer.PerUnit);
        Assert.False(FiscalAddonService.Active(org, Config));

        org.CommercialPaidAddonsJson = """["sdi"]""";
        Assert.True(FiscalAddonService.Active(org, Config));
        Assert.Null(FiscalAddonService.Offer(org, metered, Config));

        org.CommercialPaidAddonsJson = "[]";
        org.CommercialCatalog = CommercialCatalogs.Legacy;
        Assert.True(FiscalAddonService.Active(org, Config));
        Assert.Null(FiscalAddonService.Offer(org, metered, Config));
    }

    [Theory]
    [InlineData(PlanTier.Starter, false)]
    [InlineData(PlanTier.Pro, false)]
    [InlineData(PlanTier.Agency, false)]
    [InlineData(PlanTier.Agency, true)]
    public void VatPlan_OneMonthlyFeeRegardlessOfUnits_ManualToolsDoNotActivateSdi(PlanTier tier, bool metered)
    {
        var config = new ConfigurationBuilder().AddConfiguration(Config)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Features:SdiSendMetering"] = "true",
                ["Billing:Addons:sdi:PriceMonthly"] = "16.90",
            }).Build();
        var org = CommercialTestWorkspace.Create(Guid.NewGuid());
        org.PlanTier = tier;
        org.CommercialRoomAllowance = 85;
        org.SubscriptionId = "sub_vat";
        org.StripeCustomerId = "cus_vat";
        org.HasPartitaIva = true;
        org.PartitaIvaNumber = "12345678901";
        org.CommercialPaidAddonsJson = "[]";
        if (tier != PlanTier.Agency) Assert.DoesNotContain("fiscal", CommercialEntitlements.Resolve(org, config).Modules);
        Assert.False(FiscalAddonService.Active(org, config));
        var offer = Assert.IsType<FiscalOffer>(FiscalAddonService.Offer(org, metered, config));
        Assert.False(offer.PerUnit);
        Assert.Equal(16.90m, offer.PriceMonthly);
        Assert.Equal(50, SdiSendUsage.IncludedMonthlySends(config));
        org.CommercialPaidAddonsJson = """["sdi"]""";
        Assert.Contains("fiscal", CommercialEntitlements.Resolve(org, config).Modules);
        Assert.True(FiscalAddonService.Active(org, config));
        Assert.Null(FiscalAddonService.Offer(org, metered, config));
    }

    [Theory]
    [InlineData("supplier_smart", 0)]
    [InlineData("supplier_business", 20)]
    [InlineData("supplier_pro", 50)]
    public void SupplierSdi_IncludedByPlanWithoutASecondPurchase(string module, int limit)
    {
        var org = CommercialTestWorkspace.Create(Guid.NewGuid(), module);
        org.OrgType = OrgType.Supplier;
        org.SubscriptionId = "sub_seller";
        Assert.Null(FiscalAddonService.Offer(org, false, Config));
        Assert.Equal(limit, FiscalAddonService.SupplierLimit(org));
        Assert.Equal(limit > 0, FiscalAddonService.Active(org, Config));
        org.CommercialPaidAddonsJson = "[]";
        Assert.Equal(0, FiscalAddonService.SupplierLimit(org));
    }

    [Fact]
    public void LegacySupplierFiscal_OnlyExistingConfirmedSubscriptionsRemainActive()
    {
        var supplier = new OrgEntity { Slug = "supplier", OrgType = OrgType.Supplier, PlanTier = PlanTier.Starter };
        Assert.Null(FiscalAddonService.Offer(supplier, false, Config));

        supplier.SubscriptionStatus = SubscriptionStatus.Active;
        supplier.SubscriptionId = "sub_supplier";
        supplier.CommercialPaidAddonsJson = """["fiscal"]""";
        Assert.False(FiscalAddonService.Active(supplier, Config));
        Assert.Null(FiscalAddonService.Offer(supplier, false, Config));

        supplier.CommercialPaymentConfirmed = true;
        Assert.True(FiscalAddonService.Active(supplier, Config));
        supplier.IsActive = false;
        Assert.False(FiscalAddonService.Active(supplier, Config));
    }
}
