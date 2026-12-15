using Casazen.Core.Suppliers;
using Xunit;

namespace Casazen.Tests.Unit.Suppliers;

public class SupplierSiteTests
{
    [Theory]
    [InlineData("*.example.com")]
    [InlineData("example.com:8443")]
    [InlineData("example.com/path")]
    [InlineData("127.0.0.1")]
    [InlineData("example.com@evil.test")]
    [InlineData("https://example.com")]
    [InlineData("example..com")]
    [InlineData("local.localhost")]
    [InlineData("-unsafe.test")]
    public void InvalidDomainsRejectTheWholeUpdate(string invalid)
    {
        Assert.Null(SupplierSite.Create(true, ["example.com", invalid]));
    }

    [Fact]
    public void OriginsAreExactAndNeverIncludeOtherSubdomainsOrSchemes()
    {
        var site = SupplierSite.Create(false, [" Shop.Example.com ", "shop.example.com"]);
        Assert.NotNull(site);
        Assert.Single(site.Domains);
        Assert.True(site.Allows("https://shop.example.com"));
        Assert.False(site.Allows("http://shop.example.com"));
        Assert.False(site.Allows("https://shop.example.com:8443"));
        Assert.False(site.Allows("https://example.com"));
        Assert.False(site.Allows("https://a.shop.example.com"));
        Assert.False(site.Allows("https://shop.example.com.evil.test"));
        Assert.False(site.Allows(null));
        Assert.Null(SupplierSite.Create(true, Enumerable.Repeat("shop.example.com", 11).ToArray()));
    }
}
