using Casazen.Infrastructure.Email;
using Xunit;

namespace Casazen.Tests.Unit.Email;

public class ReservedEmailDomainsTests
{
    [Theory]
    [InlineData("guest@example.com")]
    [InlineData("guest@EXAMPLE.org")]
    [InlineData("guest@mail.example.net")]
    [InlineData("guest@example.com.")]
    [InlineData("guest@stay.test")]
    [InlineData("guest@x.invalid")]
    [InlineData("guest@host.localhost")]
    [InlineData("guest@printer.local")]
    [InlineData("guest@site.example")]
    [InlineData("guest@")]
    [InlineData("no-at-sign")]
    [InlineData(" ")]
    [InlineData(null)]
    public void IsNeverDeliveredAddress_ReservedOrMalformed_IsTrue(string? address) =>
        Assert.True(ReservedEmailDomains.IsNeverDeliveredAddress(address));

    [Theory]
    [InlineData("guest@gmail.com")]
    [InlineData("guest@example.it")]
    [InlineData("guest@myexample.com")]
    [InlineData("guest@example.com.au")]
    [InlineData("guest@testing.it")]
    public void IsNeverDeliveredAddress_RealDomain_IsFalse(string address) =>
        Assert.False(ReservedEmailDomains.IsNeverDeliveredAddress(address));
}
