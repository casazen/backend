using Casazen.Core.Entities;
using Casazen.Core.Services;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class CinComplianceRulesTests
{
    [Theory]
    [InlineData(null, "missing")]
    [InlineData("", "missing")]
    [InlineData("   ", "missing")]
    [InlineData("IT058091C27G5FFZDZ", "valid")]
    [InlineData("IT-058091-C2-7G5FFZDZ", "valid")]
    [InlineData("it 015146 a1 2holv2mz", "valid")]
    [InlineData("IT-12345-0123456789", "invalid")]
    [InlineData("015146-CNI-01894", "invalid")]
    [InlineData("BAD", "invalid")]
    public void ResolveStatus_OfficialFormat_ReturnsExpected(string? cinCode, string expected)
    {
        Assert.Equal(expected, CinComplianceRules.ResolveStatus(cinCode));
    }

    [Theory]
    [InlineData("IT048017B42742QNBZ", true)]
    [InlineData("IT-12345-0123456789", false)]
    [InlineData(null, false)]
    public void IsCompliant_OfficialFormat_ReturnsExpected(string? cinCode, bool expected)
    {
        Assert.Equal(expected, CinComplianceRules.IsCompliant(cinCode));
    }

    [Theory]
    [InlineData("IT", true)]
    [InlineData(null, true)]
    [InlineData("CH", false)]
    [InlineData(" ch ", false)]
    public void IsRequiredFor_TheCinIsItalian_ASwissPropertyOwesNone(string? country, bool expected)
    {
        var property = new Property { Country = country! };

        Assert.Equal(expected, CinComplianceRules.IsRequiredFor.Compile()(property));
    }

    [Theory]
    [InlineData("IT", "IT058091C27G5FFZDZ", "IT058091C27G5FFZDZ")]
    [InlineData("IT", "IT-12345-0123456789", "IT-12345-0123456789")]
    [InlineData("CH", "IT058091C27G5FFZDZ", null)]
    [InlineData(" ch", "IT058091C27G5FFZDZ", null)]
    public void GuestFacing_ASwissPropertyShowsNoCin_TheItalianOneKeepsItsOwn(string country, string cinCode, string? expected)
    {
        Assert.Equal(expected, CinComplianceRules.GuestFacing(country, cinCode));
    }
}
