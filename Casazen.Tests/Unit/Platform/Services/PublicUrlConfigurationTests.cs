using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class PublicUrlConfigurationTests
{
    private const string PublicSite = "https://public-site.example.test";

    [Fact]
    public async Task GetDomainConfigAsync_ConfiguredDomains_BuildsUrlsOnThem()
    {
        await using var db = CreateDb();
        var org = await SeedOrgAsync(db, subdomain: "villa-mare");

        var config = await CreateOrgDomainService(db, PublicSite, "sites.example.test").GetDomainConfigAsync(org.Id);

        Assert.Equal($"{PublicSite}/book/villa-mare", config!.PublicUrls.PathUrl);
        Assert.Equal("https://villa-mare.sites.example.test", config.PublicUrls.SubdomainUrl);
    }

    [Fact]
    public async Task GetDomainConfigAsync_NothingConfigured_UsesNoFallbackDomain()
    {
        await using var db = CreateDb();
        var org = await SeedOrgAsync(db, subdomain: "villa-mare");

        var config = await CreateOrgDomainService(db, publicSite: null, baseDomain: null).GetDomainConfigAsync(org.Id);

        Assert.Equal("/book/villa-mare", config!.PublicUrls.PathUrl);
        Assert.Null(config.PublicUrls.SubdomainUrl);
    }

    [Fact]
    public async Task SetDomainAsync_SubdomainWithoutBaseDomain_IsRefusedAndNothingChanges()
    {
        await using var db = CreateDb();
        var org = await SeedOrgAsync(db, subdomain: null);

        var result = await CreateOrgDomainService(db, PublicSite, baseDomain: " ")
            .SetDomainAsync(org.Id, PublicHostMode.CasazenSubdomain, customDomain: null, subdomain: "villa-mare");

        Assert.Equal(SetOrgDomainOutcome.SubdomainsNotConfigured, result.Outcome);
        var stored = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == org.Id);
        Assert.Equal(PublicHostMode.CasazenPath, stored.PublicHostMode);
        Assert.Null(stored.Subdomain);
    }

    [Theory]
    [InlineData(true, "https://prenota.villa-mare.test/")]
    [InlineData(false, PublicSite + "/book/villa-mare")]
    public void TryLandingUrl_BookingSiteOnTheOwnDomainOrNot_KeepsTheHostForTheOtherSurfaces(bool bookingSite, string expected)
    {
        var entitlements = new Mock<IEntitlementService>();
        entitlements.Setup(e => e.ResolveEffectiveTier(It.IsAny<Casazen.Core.Entities.Org>())).Returns(PlanTier.Pro);
        var urls = new PublicOrgSiteUrls(
            EmailTestHelpers.Links(PublicSite),
            Options.Create(new PublicHostOptions { BaseDomain = "sites.example.test" }),
            entitlements.Object,
            new TestFeatureFlags(Casazen.Core.Features.FeatureFlags.WhiteLabelHost));
        var org = new Casazen.Core.Entities.Org
        {
            Slug = "villa-mare",
            PublicHostMode = PublicHostMode.CustomDomain,
            CustomDomain = "prenota.villa-mare.test",
            DomainVerificationStatus = DomainVerificationStatus.Verified,
            BookingSiteOnOwnDomain = bookingSite,
        };

        Assert.Equal(expected, urls.TryLandingUrl(org));
        Assert.Equal("prenota.villa-mare.test", urls.OwnHost(org));
    }

    private static OrgDomainService CreateOrgDomainService(AppDbContext db, string? publicSite, string? baseDomain)
    {
        var entitlements = new Mock<IEntitlementService>();
        entitlements.Setup(e => e.CanUseCustomDomainAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        return new OrgDomainService(
            db,
            entitlements.Object,
            Mock.Of<IDomainVerificationService>(),
            Mock.Of<IPublicHostResolver>(),
            Options.Create(new PublicHostOptions { BaseDomain = baseDomain }),
            EmailTestHelpers.Links(publicSite),
            new PublicOrgSiteUrls(
                EmailTestHelpers.Links(publicSite),
                Options.Create(new PublicHostOptions { BaseDomain = baseDomain }),
                entitlements.Object),
            Mock.Of<IVercelDomainsClient>(),
            TimeProvider.System);
    }

    private static AppDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<Casazen.Core.Entities.Org> SeedOrgAsync(AppDbContext db, string? subdomain)
    {
        var org = new Casazen.Core.Entities.Org
        {
            Name = "Villa Mare",
            DisplayName = "Villa Mare",
            Slug = "villa-mare",
            ContactEmail = "info@villa-mare.test",
            Subdomain = subdomain,
            PublicHostMode = subdomain is null ? PublicHostMode.CasazenPath : PublicHostMode.CasazenSubdomain,
        };
        db.Orgs.Add(org);
        await db.SaveChangesAsync();
        return org;
    }
}
