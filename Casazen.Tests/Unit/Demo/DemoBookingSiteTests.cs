using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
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
}
