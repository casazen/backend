using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Casazen.Tests.Unit.Demo;

public class DemoBookingSiteTests
{
    [Fact]
    public void IsSample_OnlyAllowsFictitiousOnSiteStays()
    {
        var arrival = new DateTime(2027, 6, 12);
        var stay = new DirectBookingCreateInput(Guid.NewGuid(), arrival, arrival.AddDays(2),
            2, 0, DemoBookingSite.SampleGuest, "TEST", "", null, PaymentOption.OnSite);
        Assert.True(DemoBookingSite.IsSample(stay));
        Assert.False(DemoBookingSite.IsSample(stay with { PaymentOption = PaymentOption.Immediate }));
        Assert.False(DemoBookingSite.IsSample(stay with { MarketingConsent = true }));
        Assert.False(DemoBookingSite.IsSample(stay with { Guest = stay.Guest with { Email = "other@example.org" } }));
    }

    [Fact]
    public void Includes_UnconfiguredSite_AlwaysDisabled()
    {
        var site = new DemoBookingSite();
        Assert.False(site.Includes(new Casazen.Core.Entities.Org { Id = Guid.NewGuid(), IsActive = true }));
        Assert.False(site.Includes(Guid.NewGuid(), Guid.NewGuid()));
    }

    [Fact]
    public void MapAddress_RequiresTheConfiguredSitePropertyAndPublicAddress()
    {
        var site = new DemoBookingSite();
        var org = Guid.NewGuid();
        var house = Guid.NewGuid();
        var other = Guid.NewGuid();
        var unlisted = Guid.NewGuid();
        Assert.Null(site.MapAddress(org, house));
        site.Enable(org, [house, other], mapAddresses: new() { [house] = "Via Test 3", [unlisted] = "Not listed" });
        Assert.Equal("Via Test 3", site.MapAddress(org, house));
        Assert.Null(site.MapAddress(org, other));
        Assert.Null(site.MapAddress(org, unlisted));
        Assert.Null(site.MapAddress(Guid.NewGuid(), house));
    }

    [Fact]
    public void Sandbox_RequiresExplicitOptInAndBothTestKeys()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Stripe:PublishableKey"] = "pk_test_example";
        config["Stripe:SecretKey"] = "sk_test_example";
        Assert.False(DemoBookingSite.SandboxEnabled(config));
        config["DemoSite:AllowSandbox"] = "true";
        Assert.True(DemoBookingSite.SandboxEnabled(config));
        config["Stripe:SecretKey"] = "invalid";
        Assert.False(DemoBookingSite.SandboxEnabled(config));
    }

    [Theory]
    [InlineData("""[{"type":"CreateCleaningRequest","config":{}}]""", true)]
    [InlineData("""[{"type":"CreateCleaningRequest"},{"type":"MessageToGuest"}]""", false)]
    [InlineData("[]", false)]
    public void Replay_OnlyInvokesTheCleaningAction(string actions, bool expected) =>
        Assert.Equal(expected, DemoBookingSite.CleaningOnly(new Routine { ActionsJson = actions }));

    [Fact]
    public void DemoRates_StayScopedAndNeverReplaceAnOfficialQuote()
    {
        var site = new DemoBookingSite();
        var property = new Property { OrgId = Guid.NewGuid(), IsTestData = true, City = "Test", ComuneIstatCode = "123456", Country = "IT" };
        var summer = new DemoSeason(Guid.NewGuid(), "123456", "Test", 1.5m, 14, 10, "04-01", "09-30", new DateOnly(2026, 1, 1));
        var winter = summer with { Id = Guid.NewGuid(), Amount = 0, Start = "10-01", End = "03-31" };
        site.Enable(property.OrgId, [property.Id], rates: [summer.AsRate(), winter.AsRate()]);
        var stay = new TouristTaxStay(new DateOnly(2027, 6, 12), new DateOnly(2027, 6, 19), 2, 1, [10]);
        var missing = TouristTaxCalculator.Calculate([], stay);
        var result = site.WithFallback(property, stay, missing);
        Assert.Equal(21m, result.Amount);
        Assert.Equal(0m, site.WithFallback(property, new TouristTaxStay(new DateOnly(2026, 12, 21), new DateOnly(2026, 12, 24), 2, 0), missing).Amount);
        Assert.Same(result, site.WithFallback(property, stay, result));
        Assert.Empty(site.Rates(Guid.NewGuid(), TouristTaxComune.ForProperty(property)));
        property.IsTestData = false;
        Assert.Same(missing, site.WithFallback(property, stay, missing));
    }
}
