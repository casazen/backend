using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Regulatory;
using Casazen.Core.Suppliers;

namespace Casazen.Web.DTOs.Supplier;

public static class SupplierComuniView
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<string> IstatCodes(SupplierProfile profile) => ReadStrings(profile.ComuneIstatCodesJson);

    public static IReadOnlyList<string> Written(SupplierProfile profile) => ReadStrings(profile.ComuniJson);

    public static IReadOnlyList<string> LookupCodes(SupplierProfile profile) =>
        IstatCodes(profile)
            .Concat(SupplierCoverageAreas.ReadRadiusAreas(profile.RadiusAreasJson).Select(area => area.ComuneIstatCode))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    // The host and public payloads gained the zone after their shape was frozen: a supplier without regions or radii keeps the old one.
    public static SupplierCoverageDto? CoverageOrNull(SupplierProfile profile, IReadOnlyDictionary<string, Comune>? listed) =>
        SupplierCoverageAreas.HasAny(profile) ? Coverage(profile, listed) : null;

    public static SupplierCoverageDto Coverage(SupplierProfile profile, IReadOnlyDictionary<string, Comune>? listed) => new()
    {
        Regions = SupplierCoverageAreas.ReadRegions(profile.RegionIstatCodesJson)
            .Select(ItalianRegions.FindByIstatCode)
            .OfType<ItalianRegion>()
            .Select(region => new SupplierCoverageRegionDto { IstatCode = region.IstatCode, Code = region.Code, Name = region.Name })
            .ToList(),
        RadiusAreas = SupplierCoverageAreas.ReadRadiusAreas(profile.RadiusAreasJson)
            .Select(area => new SupplierCoverageRadiusDto
            {
                ComuneIstatCode = area.ComuneIstatCode,
                ComuneName = listed is not null && listed.TryGetValue(area.ComuneIstatCode, out var comune) ? comune.Name : null,
                ProvinceCode = listed is not null && listed.TryGetValue(area.ComuneIstatCode, out var centre) ? centre.ProvinceCode : null,
                RadiusKm = area.RadiusKm,
            })
            .ToList(),
    };

    /// <summary>
    /// Names of the comuni of the profile: the chosen ones by the name of the list (their ISTAT code when the list does not
    /// have the code), then what was written as text, without repeating a name.
    /// </summary>
    public static IReadOnlyList<string> Names(SupplierProfile profile, IReadOnlyDictionary<string, Comune>? listed)
    {
        var names = new List<string>();
        foreach (var code in IstatCodes(profile))
            names.Add(listed is not null && listed.TryGetValue(code, out var comune) ? comune.Name : code);

        foreach (var written in Written(profile))
        {
            if (!names.Contains(written, StringComparer.OrdinalIgnoreCase))
                names.Add(written);
        }

        return names;
    }

    private static IReadOnlyList<string> ReadStrings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, JsonOpts) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

public class SupplierCoverageDto
{
    public IReadOnlyList<SupplierCoverageRegionDto> Regions { get; set; } = [];

    public IReadOnlyList<SupplierCoverageRadiusDto> RadiusAreas { get; set; } = [];
}

public class SupplierCoverageRegionDto
{
    public string IstatCode { get; set; } = string.Empty;

    public string Code { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}

public class SupplierCoverageRadiusDto
{
    public string ComuneIstatCode { get; set; } = string.Empty;

    public string? ComuneName { get; set; }

    public string? ProvinceCode { get; set; }

    public int RadiusKm { get; set; }
}

public class SupplierRadiusAreaRequest
{
    public string ComuneIstatCode { get; set; } = string.Empty;

    public int RadiusKm { get; set; }
}

