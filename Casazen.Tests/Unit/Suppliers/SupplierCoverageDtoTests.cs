using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Suppliers;
using Casazen.Web.DTOs.Supplier;
using Xunit;

namespace Casazen.Tests.Unit.Suppliers;

public class SupplierCoverageDtoTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void PickerFrom_ASupplierWithToscanaAnd20KmFromMilano_ShowsBothToTheHost()
    {
        var milano = new Comune { IstatCode = "015146", Name = "Milano", ProvinceCode = "MI", RegionIstatCode = "03" };
        var supplier = Supplier(regions: ["09"], radii: [new SupplierRadiusArea("015146", 20)]);

        var coverage = JsonSerializer.SerializeToElement(SupplierPickerDto.From(supplier, new Dictionary<string, Comune> { ["015146"] = milano }), Web)
            .GetProperty("coverage");

        var region = Assert.Single(coverage.GetProperty("regions").EnumerateArray());
        Assert.Equal(("09", "TOS", "Toscana"), (region.GetProperty("istatCode").GetString(), region.GetProperty("code").GetString(), region.GetProperty("name").GetString()));
        var radius = Assert.Single(coverage.GetProperty("radiusAreas").EnumerateArray());
        Assert.Equal(("015146", "Milano", "MI", 20),
            (radius.GetProperty("comuneIstatCode").GetString(), radius.GetProperty("comuneName").GetString(), radius.GetProperty("provinceCode").GetString(), radius.GetProperty("radiusKm").GetInt32()));
    }

    [Fact]
    public void PickerFrom_ASupplierWithOnlyComuni_SendsNoCoverage()
    {
        var json = JsonSerializer.SerializeToElement(SupplierPickerDto.From(Supplier()), Web);

        Assert.False(json.TryGetProperty("coverage", out _));
    }

    private static SupplierProfile Supplier(string[]? regions = null, SupplierRadiusArea[]? radii = null) => new()
    {
        OrgId = Guid.NewGuid(),
        Status = SupplierStatus.Active,
        LegalName = "Fornitore di prova",
        Phone = "+390000000",
        Email = "fornitore@example.com",
        ComuniJson = """["Firenze"]""",
        RegionIstatCodesJson = SupplierCoverageAreas.WriteRegions(regions ?? []),
        RadiusAreasJson = SupplierCoverageAreas.WriteRadiusAreas(radii ?? []),
    };
}
