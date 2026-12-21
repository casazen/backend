using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class NativeIdentificationTests
{
    private static IConfiguration Config(bool enabled = true) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:CheckInIdentityVerification"] = enabled.ToString(),
            ["Features:OctorateConnector"] = "true",
            ["Billing:Addons:identification:PriceMonthly"] = "20",
            ["Billing:Addons:identification:PriceId"] = "price_id",
            ["Billing:OwnerAddons:identification:PriceMonthly"] = "15",
            ["Billing:AgencyUsage:Monthly:identification"] = "5",
            ["Billing:AgencyUsage:Prices:identification"] = "price_metered",
        }).Build();

    private static JsonElement[] Catalog(IConfiguration configuration, int catalog = CommercialCatalogs.Current)
    {
        var result = Assert.IsType<OkObjectResult>(new CommercialCatalogController(configuration).Get(catalog));
        return JsonSerializer.SerializeToElement(result.Value).EnumerateArray().ToArray();
    }

    [Fact]
    public void CatalogListsIdentificationAsIncludedEvenWithHistoricalPricesConfigured()
    {
        var offers = Catalog(Config());
        var identity = offers.Single(a => a.GetProperty("Code").GetString() == "identification");
        Assert.Equal("short-rent", identity.GetProperty("Context").GetString());
        Assert.Equal(["Starter", "Pro", "Scale"], identity.GetProperty("IncludedInPlans").EnumerateArray().Select(p => p.GetString()));
        Assert.True(identity.GetProperty("AgencyIncluded").GetBoolean());
        Assert.True(identity.GetProperty("AgencyPurchasable").GetBoolean());
        Assert.False(identity.GetProperty("Purchasable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, identity.GetProperty("PriceMonthly").ValueKind);
        Assert.Equal(JsonValueKind.Null, identity.GetProperty("OwnerOffer").GetProperty("PriceMonthly").ValueKind);
        Assert.Equal(JsonValueKind.Null, identity.GetProperty("AgencyPriceMonthly").ValueKind);
        var channels = offers.Single(a => a.GetProperty("Code").GetString() == "channels");
        Assert.Equal(["Scale"], channels.GetProperty("IncludedInPlans").EnumerateArray().Select(p => p.GetString()));
        Assert.True(channels.GetProperty("AgencyIncluded").GetBoolean());
        Assert.DoesNotContain(Catalog(Config(false)), a => a.GetProperty("Code").GetString() == "identification");
    }

    [Theory]
    [InlineData(PlanTier.Starter)]
    [InlineData(PlanTier.Pro)]
    [InlineData(PlanTier.Scale)]
    [InlineData(PlanTier.Agency)]
    public void IncludedIdentificationNeedsAnActiveSubscriptionAndAnEnabledFeature(PlanTier tier)
    {
        var org = new OrgEntity
        {
            PlanTier = tier,
            SubscriptionStatus = SubscriptionStatus.Active,
            CommercialPaymentConfirmed = true,
            CommercialPaidAddonsJson = "[]",
        };

        Assert.True(CommercialModuleAccess.Allows(org, "identification", Config()));
        Assert.False(CommercialModuleAccess.Allows(org, "identification", Config(false)));
        org.SubscriptionStatus = SubscriptionStatus.Canceled;
        Assert.False(CommercialModuleAccess.Allows(org, "identification", Config()));
    }

    [Theory]
    [InlineData("Starter")]
    [InlineData("Pro")]
    [InlineData("Scale")]
    [InlineData("Agency")]
    public void SignupAndCheckoutIncludeIdentityOnlyInShortTermAreas(string tier)
    {
        var agency = tier == "Agency";
        var selection = new CommercialSignup
        {
            PlanTier = tier,
            Profile = agency ? "agency" : "owner",
            AgencyName = agency ? "Test" : null,
            Addons = tier is "Scale" or "Agency" ? ["identification", "channels"] : ["identification"],
        };

        Assert.Null(selection.Validate());
        Assert.Null((selection with { RentalArea = "Both" }).Validate());
        Assert.NotNull((selection with { RentalArea = "LongTerm", Addons = ["identification"] }).Validate());
        var checkout = StripeBillingService.BuildCommercialCheckoutOptions("cus_test", "price_base",
            "https://example.test", "https://example.test", [], selection,
            _ => throw new InvalidOperationException("Unexpected monthly fee"),
            _ => throw new InvalidOperationException("Unexpected property fee"));
        Assert.Equal("price_base", Assert.Single(checkout.LineItems).Price);
    }

    [Theory]
    [InlineData(CommercialCatalogs.Legacy)]
    [InlineData(CommercialCatalogs.Addons2026)]
    public void EarlierCatalogsIncludeIdentificationWithoutAnExtraFee(int version)
    {
        var config = Config();
        var offer = Catalog(config, version).Single(a => a.GetProperty("Code").GetString() == "identification");
        Assert.True(offer.GetProperty("AgencyIncluded").GetBoolean());
        Assert.Equal(JsonValueKind.Null, offer.GetProperty("AgencyPriceMonthly").ValueKind);
        Assert.Equal(JsonValueKind.Null, offer.GetProperty("PriceMonthly").ValueKind);
        Assert.False(offer.GetProperty("Purchasable").GetBoolean());
        Assert.Null(new CommercialSignup { Addons = ["identification"] }.Validate(version));

        var org = new OrgEntity
        {
            PlanTier = PlanTier.Agency,
            SubscriptionStatus = SubscriptionStatus.Active,
            CommercialCatalog = version,
            CommercialPaymentConfirmed = true,
            CommercialPaidAddonsJson = "[]",
        };
        foreach (var tier in Enum.GetValues<PlanTier>())
        {
            org.PlanTier = tier;
            Assert.True(CommercialModuleAccess.Allows(org, "identification", config));
            Assert.False(CommercialModuleAccess.Allows(org, "identification", Config(false)));
        }
        org.PlanTier = PlanTier.Agency;
        org.CommercialPaidAddonsJson = """["identification"]""";
        Assert.True(CommercialModuleAccess.Allows(org, "identification", config));
        var checkout = StripeBillingService.BuildCommercialCheckoutOptions("cus_test", "price_base",
            "https://example.test", "https://example.test", [],
            new CommercialSignup { Profile = "agency", PlanTier = "Agency", AgencyName = "Test", Addons = ["identification"] },
            _ => "price_metered", catalog: version);
        Assert.Equal("price_base", Assert.Single(checkout.LineItems).Price);
    }
}
