using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Regulatory;

namespace Casazen.Core.Suppliers;

public sealed record SupplierRadiusArea(string ComuneIstatCode, int RadiusKm);

public static class SupplierCoverageAreas
{
    public const int MinRadiusKm = 1;
    public const int MaxRadiusKm = 200;
    public const int MaxRadiusAreas = 10;

    public const string DisabledCode = "coverage_areas_disabled";
    public const string DisabledMessageKey = "CoverageAreasDisabled";
    public const string RegionUnknownCode = "coverage_region_unknown";
    public const string RegionUnknownMessageKey = "CoverageRegionUnknown";
    public const string RadiusInvalidCode = "coverage_radius_invalid";
    public const string RadiusInvalidMessageKey = "CoverageRadiusInvalid";
    public const string TooManyRadiusAreasCode = "coverage_radius_too_many";
    public const string TooManyRadiusAreasMessageKey = "CoverageRadiusTooMany";

    private const double MeanEarthRadiusKm = 6371.0088;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<string> ReadRegions(string? json) =>
        ReadArray(json)
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => ItalianRegions.FindByIstatCode(item.GetString()?.Trim())?.IstatCode)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();

    public static IReadOnlyList<SupplierRadiusArea> ReadRadiusAreas(string? json)
    {
        var areas = new List<SupplierRadiusArea>();
        foreach (var item in ReadArray(json))
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("comuneIstatCode", out var code)
                || code.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("radiusKm", out var radius)
                || !radius.TryGetInt32(out var km))
                continue;

            var istatCode = code.GetString()!.Trim();
            if (ComuneRules.IsIstatCode(istatCode) && IsValidRadius(km))
                areas.Add(new SupplierRadiusArea(istatCode, km));
        }

        return areas;
    }

    public static string WriteRegions(IEnumerable<string> regionIstatCodes) =>
        JsonSerializer.Serialize(regionIstatCodes, JsonOpts);

    public static string WriteRadiusAreas(IEnumerable<SupplierRadiusArea> areas) =>
        JsonSerializer.Serialize(areas, JsonOpts);

    public static bool IsValidRadius(int km) => km is >= MinRadiusKm and <= MaxRadiusKm;

    public static bool HasAny(SupplierProfile profile) =>
        ReadRegions(profile.RegionIstatCodesJson).Count > 0 || ReadRadiusAreas(profile.RadiusAreasJson).Count > 0;

    public static ItalianRegion? FindRegion(string? value)
    {
        var trimmed = value?.Trim();
        return ItalianRegions.FindByIstatCode(trimmed) ?? ItalianRegions.FindByCode(trimmed);
    }

    public static double DistanceKm(decimal latitudeA, decimal longitudeA, decimal latitudeB, decimal longitudeB)
    {
        static double Radians(decimal degrees) => (double)degrees * Math.PI / 180;

        var dLat = Radians(latitudeB - latitudeA);
        var dLon = Radians(longitudeB - longitudeA);
        var h = Math.Pow(Math.Sin(dLat / 2), 2)
                + Math.Cos(Radians(latitudeA)) * Math.Cos(Radians(latitudeB)) * Math.Pow(Math.Sin(dLon / 2), 2);
        return 2 * MeanEarthRadiusKm * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    private static IReadOnlyList<JsonElement> ReadArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().Select(item => item.Clone()).ToList()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
