using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class SupplierCoverageAreasMatcherTests
{
    private const string Toscana = "09";
    private const string EmiliaRomagna = "08";

    [Fact]
    public async Task FilterAsync_PropertyInFirenze_FindsTheSupplierWhoCoversAllOfToscana()
    {
        await using var db = await CreateDbWithTheListAsync();
        var toscana = Supplier(regions: [Toscana]);
        var emilia = Supplier(regions: [EmiliaRomagna]);

        var found = await Matcher(db).FilterAsync([toscana, emilia], Property(ComuneTestData.Firenze, "Firenze"));

        Assert.Equal([toscana.OrgId], found.Select(s => s.OrgId));
    }

    [Fact]
    public async Task FilterAsync_PropertyInFirenzeKnownOnlyByName_FindsTheToscanaSupplier()
    {
        await using var db = await CreateDbWithTheListAsync();
        var toscana = Supplier(regions: [Toscana]);

        Assert.Single(await Matcher(db).FilterAsync([toscana], new ComuneTarget(null, "Firenze")));
    }

    [Fact]
    public async Task FilterAsync_PropertyInLimbiate_FindsTheSupplierWithin20KmOfMilano()
    {
        await using var db = await CreateDbWithTheListAsync();
        var milano20 = Supplier(radii: [new SupplierRadiusArea(ComuneTestData.Milano, 20)]);

        var found = await Matcher(db).FilterAsync([milano20], Property(ComuneTestData.Limbiate, "Limbiate"));

        Assert.Equal([milano20.OrgId], found.Select(s => s.OrgId));
    }

    [Theory]
    [InlineData(ComuneTestData.Seregno, "Seregno")]
    [InlineData(ComuneTestData.Como, "Como")]
    [InlineData(ComuneTestData.Firenze, "Firenze")]
    public async Task FilterAsync_PropertyOutsideTheRadius_DoesNotFindTheSupplier(string istatCode, string city)
    {
        await using var db = await CreateDbWithTheListAsync();
        var milano20 = Supplier(radii: [new SupplierRadiusArea(ComuneTestData.Milano, 20)]);

        Assert.Empty(await Matcher(db).FilterAsync([milano20], Property(istatCode, city)));
    }

    [Fact]
    public async Task FilterAsync_ARadiusIsMeasuredToTheHouseWhenTheHostPlacedIt()
    {
        await using var db = await CreateDbWithTheListAsync();
        var milano20 = Supplier(radii: [new SupplierRadiusArea(ComuneTestData.Milano, 20)]);
        var houseOnTheMilanoSideOfSeregno = Property(ComuneTestData.Seregno, "Seregno", latitude: 45.6300m, longitude: 9.2000m);

        Assert.Single(await Matcher(db).FilterAsync([milano20], houseOnTheMilanoSideOfSeregno));
    }

    [Fact]
    public async Task FilterAsync_ARegionDoesNotSpillIntoTheNextOne()
    {
        await using var db = await CreateDbWithTheListAsync();
        var toscana = Supplier(regions: [Toscana]);

        Assert.Empty(await Matcher(db).FilterAsync([toscana], Property(ComuneTestData.Bologna, "Bologna")));
        Assert.Empty(await Matcher(db).FilterAsync([toscana], Property(ComuneTestData.Limbiate, "Limbiate")));
    }

    [Fact]
    public async Task FilterAnyAsync_ComuniRegionsAndRadiiTogether_ListEachSupplierOnce()
    {
        await using var db = await CreateDbWithTheListAsync();
        var everywhere = Supplier(regions: [Toscana], radii: [new SupplierRadiusArea(ComuneTestData.Milano, 20)]);
        var picked = Supplier(chosen: [ComuneTestData.Firenze]);

        var found = await Matcher(db).FilterAnyAsync(
            [everywhere, picked],
            [Property(ComuneTestData.Firenze, "Firenze"), Property(ComuneTestData.Limbiate, "Limbiate")]);

        Assert.Equal([everywhere.OrgId, picked.OrgId], found.Select(s => s.OrgId));
    }

    [Fact]
    public async Task FilterAsync_FlagOff_RegionsAndRadiiAreIgnoredAsBefore()
    {
        await using var db = await CreateDbWithTheListAsync();
        var toscana = Supplier(regions: [Toscana]);
        var milano20 = Supplier(radii: [new SupplierRadiusArea(ComuneTestData.Milano, 20)]);
        var off = new SupplierComuneMatcher(new ComuneDirectory(db), new TestFeatureFlags());

        Assert.Empty(await off.FilterAsync([toscana], Property(ComuneTestData.Firenze, "Firenze")));
        Assert.Empty(await off.FilterAsync([milano20], Property(ComuneTestData.Limbiate, "Limbiate")));
    }

    [Fact]
    public async Task FilterAsync_ListNotImported_StillMeasuresTheRadiusFromTheCodes()
    {
        await using var db = CreateDb();
        var milano20 = Supplier(radii: [new SupplierRadiusArea(ComuneTestData.Milano, 20)]);

        Assert.Single(await Matcher(db).FilterAsync([milano20], Property(ComuneTestData.Limbiate, "Limbiate")));
        Assert.Empty(await Matcher(db).FilterAsync([milano20], Property(ComuneTestData.Como, "Como")));
    }

    [Fact]
    public void ForProperty_AHouseWithoutAPosition_IsMeasuredFromItsComune()
    {
        var target = ComuneTarget.ForProperty(new Property { City = "Limbiate", ComuneIstatCode = ComuneTestData.Limbiate });

        Assert.Null(target.Latitude);
        Assert.Null(target.Longitude);
    }

    [Theory]
    [InlineData("[]", 0)]
    [InlineData("not json", 0)]
    [InlineData("""[{"comuneIstatCode":"015146","radiusKm":20}]""", 1)]
    [InlineData("""[{"comuneIstatCode":"015146","radiusKm":0},{"comuneIstatCode":"Milano","radiusKm":20}]""", 0)]
    public void ReadRadiusAreas_KeepsOnlyWellFormedAreas(string json, int expected)
    {
        Assert.Equal(expected, SupplierCoverageAreas.ReadRadiusAreas(json).Count);
    }

    [Fact]
    public void DistanceKm_MilanoToLimbiate_IsAbout15Km()
    {
        Assert.InRange(SupplierCoverageAreas.DistanceKm(45.4669m, 9.1900m, 45.5972m, 9.1300m), 14.5, 15.5);
    }

    private static ComuneTarget Property(string istatCode, string city, decimal? latitude = null, decimal? longitude = null) =>
        ComuneTarget.ForProperty(new Property
        {
            City = city,
            ComuneIstatCode = istatCode,
            Latitude = latitude ?? 0m,
            Longitude = longitude ?? 0m,
        });

    private static SupplierComuneMatcher Matcher(AppDbContext db) =>
        new(new ComuneDirectory(db), new TestFeatureFlags(FeatureFlags.SupplierCoverageAreas));

    private static SupplierProfile Supplier(string[]? chosen = null, string[]? regions = null, SupplierRadiusArea[]? radii = null) => new()
    {
        OrgId = Guid.NewGuid(),
        Status = SupplierStatus.Active,
        LegalName = "Fornitore di prova",
        Phone = "+390000000",
        Email = $"{Guid.NewGuid():N}@example.test",
        ComuneIstatCodesJson = System.Text.Json.JsonSerializer.Serialize(chosen ?? []),
        RegionIstatCodesJson = SupplierCoverageAreas.WriteRegions(regions ?? []),
        RadiusAreasJson = SupplierCoverageAreas.WriteRadiusAreas(radii ?? []),
    };

    private static async Task<AppDbContext> CreateDbWithTheListAsync()
    {
        var db = CreateDb();
        await ComuneTestData.ImportSampleAsync(db);
        return db;
    }

    private static AppDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
}
