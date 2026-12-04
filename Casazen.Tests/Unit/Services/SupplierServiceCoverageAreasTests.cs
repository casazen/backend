using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Http;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class SupplierServiceCoverageAreasTests
{
    [Fact]
    public async Task UpdateProfileAsync_ToscanaAnd20KmFromMilano_AreFoundFromFirenzeAndLimbiateButNotFromComo()
    {
        await using var db = await CreateDbAsync();
        var service = CreateService(db, on: true);
        var orgId = await SeedActiveSupplierAsync(db);

        await service.UpdateProfileAsync(orgId, null, null, null, null, null, null, null,
            coverageRegions: ["TOS"],
            coverageRadiusAreas: [new SupplierRadiusArea(ComuneTestData.Milano, 20)]);

        Assert.Contains(await service.GetActiveByComuneAsync(new ComuneTarget(ComuneTestData.Firenze, "Firenze"), "cleaning"), s => s.OrgId == orgId);
        Assert.Contains(await service.GetActiveByComuneAsync(new ComuneTarget(ComuneTestData.Limbiate, "Limbiate"), "cleaning"), s => s.OrgId == orgId);
        Assert.DoesNotContain(await service.GetActiveByComuneAsync(new ComuneTarget(ComuneTestData.Como, "Como"), "cleaning"), s => s.OrgId == orgId);
    }

    [Fact]
    public async Task UpdateProfileAsync_StoresTheRegionIstatCodeAndOneRadiusPerComune()
    {
        await using var db = await CreateDbAsync();
        var service = CreateService(db, on: true);
        var orgId = await SeedActiveSupplierAsync(db);

        var profile = await service.UpdateProfileAsync(orgId, null, null, null, null, null, null, null,
            coverageRegions: ["TOS", "09", " tos "],
            coverageRadiusAreas: [new SupplierRadiusArea(ComuneTestData.Milano, 10), new SupplierRadiusArea(ComuneTestData.Milano, 20)]);

        Assert.Equal(["09"], SupplierCoverageAreas.ReadRegions(profile!.RegionIstatCodesJson));
        Assert.Equal([new SupplierRadiusArea(ComuneTestData.Milano, 20)], SupplierCoverageAreas.ReadRadiusAreas(profile.RadiusAreasJson));
    }

    [Fact]
    public async Task UpdateProfileAsync_AnActiveSupplierWithARegion_CanDropItsComuni()
    {
        await using var db = await CreateDbAsync();
        var service = CreateService(db, on: true);
        var orgId = await SeedActiveSupplierAsync(db);

        var profile = await service.UpdateProfileAsync(orgId, null, null, null, null, [], null, null,
            comuneIstatCodes: [], coverageRegions: ["09"]);

        Assert.Equal(SupplierStatus.Active, profile!.Status);
        Assert.Equal("[]", profile.ComuniJson);
    }

    [Fact]
    public async Task UpdateProfileAsync_FlagOff_RefusesRegionsAndRadiiButTakesEmptyLists()
    {
        await using var db = await CreateDbAsync();
        var service = CreateService(db, on: false);
        var orgId = await SeedActiveSupplierAsync(db);

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => service.UpdateProfileAsync(
            orgId, null, null, null, null, null, null, null, coverageRegions: ["09"]));
        Assert.Equal(SupplierCoverageAreas.DisabledCode, ex.Code);

        var profile = await service.UpdateProfileAsync(orgId, null, null, null, null, null, null, null,
            coverageRegions: [], coverageRadiusAreas: []);
        Assert.Equal("[]", profile!.RegionIstatCodesJson);
    }

    [Theory]
    [InlineData("Atlantide", 20, SupplierCoverageAreas.RegionUnknownCode)]
    [InlineData(null, 0, SupplierCoverageAreas.RadiusInvalidCode)]
    [InlineData(null, 201, SupplierCoverageAreas.RadiusInvalidCode)]
    public async Task UpdateProfileAsync_InvalidArea_IsRefusedAndNothingIsSaved(string? region, int radiusKm, string code)
    {
        await using var db = await CreateDbAsync();
        var service = CreateService(db, on: true);
        var orgId = await SeedActiveSupplierAsync(db);

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => service.UpdateProfileAsync(
            orgId, null, null, null, null, null, null, null,
            coverageRegions: region is null ? null : [region],
            coverageRadiusAreas: [new SupplierRadiusArea(ComuneTestData.Milano, radiusKm)]));

        Assert.Equal(code, ex.Code);
        db.ChangeTracker.Clear();
        var stored = await db.SupplierProfiles.SingleAsync(sp => sp.OrgId == orgId);
        Assert.Equal(("[]", "[]"), (stored.RegionIstatCodesJson, stored.RadiusAreasJson));
    }

    [Theory]
    [InlineData("999999")]
    [InlineData("Milano")]
    public async Task UpdateProfileAsync_ARadiusAroundAComuneNotInTheList_IsRefused(string centre)
    {
        await using var db = await CreateDbAsync();
        var service = CreateService(db, on: true);
        var orgId = await SeedActiveSupplierAsync(db);

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => service.UpdateProfileAsync(
            orgId, null, null, null, null, null, null, null,
            coverageRadiusAreas: [new SupplierRadiusArea(centre, 20)]));

        Assert.Equal(ComuneErrorCodes.IstatUnknown, ex.Code);
    }

    [Fact]
    public async Task UpdateProfileAsync_MoreThanTenRadii_IsRefused()
    {
        await using var db = await CreateDbAsync();
        var service = CreateService(db, on: true);
        var orgId = await SeedActiveSupplierAsync(db);
        var radii = Enumerable.Range(1, SupplierCoverageAreas.MaxRadiusAreas + 1).Select(km => new SupplierRadiusArea(ComuneTestData.Milano, km)).ToList();

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => service.UpdateProfileAsync(
            orgId, null, null, null, null, null, null, null, coverageRadiusAreas: radii));

        Assert.Equal(SupplierCoverageAreas.TooManyRadiusAreasCode, ex.Code);
    }

    private static async Task<Guid> SeedActiveSupplierAsync(AppDbContext db)
    {
        var org = new OrgEntity
        {
            Name = "Zona Srl",
            Slug = $"zona-{Guid.NewGuid():N}"[..30],
            DisplayName = "Zona Srl",
            ContactEmail = $"{Guid.NewGuid():N}@example.com",
            OrgType = OrgType.Supplier,
        };
        db.Orgs.Add(org);
        db.SupplierProfiles.Add(new SupplierProfile
        {
            GuestPortalMarketplaceEnabled = true,
            OrgId = org.Id,
            Email = org.ContactEmail,
            LegalName = org.DisplayName,
            Phone = "+39 06 333333",
            Status = SupplierStatus.Active,
            Bio = "Pulizie tra un ospite e l'altro",
            ComuniJson = """["Roma"]""",
            CategoriesJson = """["cleaning"]""",
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return org.Id;
    }

    private static SupplierService CreateService(AppDbContext db, bool on)
    {
        var flags = on ? new TestFeatureFlags(FeatureFlags.SupplierCoverageAreas) : new TestFeatureFlags();
        return new(
            db,
            Mock.Of<IEmailQueue>(),
            EmailTestHelpers.Links(),
            Mock.Of<ISafeExternalHttpClient>(),
            ComuneTestServices.Pilots(db),
            ComuneTestServices.Directory(db),
            ComuneTestServices.Matcher(db, flags),
            LegalTestServices.Legal(),
            NullLogger<SupplierService>.Instance,
            flags);
    }

    private static async Task<AppDbContext> CreateDbAsync()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        await ComuneTestData.ImportSampleAsync(db);
        return db;
    }
}
