using Casazen.Core.Properties.Services;
using Xunit;

namespace Casazen.Tests.Unit.Properties.Services;

public class PropertyPlannerIdentityTests
{
    [Theory]
    [InlineData(" blr ", "BLR")]
    [InlineData("a1", "A1")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void NormalizeShortCode_TrimsAndUppercases(string? input, string? expected) =>
        Assert.Equal(expected, PropertyPlannerIdentity.NormalizeShortCode(input));

    [Theory]
    [InlineData("AB", true)]
    [InlineData("AB12", true)]
    [InlineData(null, true)]
    [InlineData("A", false)]
    [InlineData("ABCDE", false)]
    [InlineData("A-B", false)]
    [InlineData("ÀB", false)]
    public void IsValidShortCode_AcceptsTwoToFourLettersOrDigits(string? code, bool expected) =>
        Assert.Equal(expected, PropertyPlannerIdentity.IsValidShortCode(code));

    [Fact]
    public void IsValidPlannerName_RejectsMoreThan24Characters()
    {
        Assert.True(PropertyPlannerIdentity.IsValidPlannerName(new string('a', 24)));
        Assert.False(PropertyPlannerIdentity.IsValidPlannerName(new string('a', 25)));
    }

    [Theory]
    [InlineData("#a1b2c3", true)]
    [InlineData("#A1B2C3", true)]
    [InlineData("a1b2c3", false)]
    [InlineData("#abc", false)]
    [InlineData(null, false)]
    public void IsValidColor_RequiresHexRgb(string? input, bool expected) =>
        Assert.Equal(expected, PropertyPlannerIdentity.IsValidColor(PropertyPlannerIdentity.NormalizeColor(input)));

    [Fact]
    public void DisplayName_FallsBackToPropertyName()
    {
        Assert.Equal("Casa", PropertyPlannerIdentity.DisplayName("Casa", null));
        Assert.Equal("Bilo", PropertyPlannerIdentity.DisplayName("Casa", "Bilo"));
    }
}
