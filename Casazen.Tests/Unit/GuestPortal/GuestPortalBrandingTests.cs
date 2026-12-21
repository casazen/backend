using Casazen.Core.GuestPortal;
using Casazen.Web.DTOs.GuestPortal;
using Xunit;

namespace Casazen.Tests.Unit.GuestPortal;

public class GuestPortalBrandingTests
{
    [Theory]
    [InlineData(null, "light")]
    [InlineData("dark", "dark")]
    [InlineData("unknown", "light")]
    public void From_StoredColorScheme_ResolvesTheSchemeOfThePublicSite(string? stored, string expected)
    {
        var org = new OrgEntity { Name = "Casa Test", DisplayName = "Casa Test", PublicColorScheme = stored };

        var branding = GuestPortalBranding.From(org);

        Assert.Equal(expected, branding.ColorScheme);
    }

    [Fact]
    public void OverviewDto_CarriesTheColorScheme()
    {
        var org = new OrgEntity { Name = "Casa Test", DisplayName = "Casa Test", PublicColorScheme = "dark" };
        var overview = new GuestPortalOverview(
            new GuestPortalStay("Casa Test", "Roma", "2026-12-20", "2026-12-22", 2, 2, "Confirmed", "TEST01", false, true),
            GuestPortalBranding.From(org),
            "it",
            [],
            null,
            false,
            false,
            new GuestPortalFeatures(false, false, false));

        var dto = GuestPortalOverviewDto.From(overview);

        Assert.Equal("dark", dto.Branding.ColorScheme);
    }
}
