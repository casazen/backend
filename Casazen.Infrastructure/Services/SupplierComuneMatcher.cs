using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;

namespace Casazen.Infrastructure.Services;

public class SupplierComuneMatcher(IComuneDirectory directory, IFeatureFlags featureFlags) : ISupplierComuneMatcher
{
    public async Task<bool> CoversAsync(SupplierProfile supplier, ComuneTarget target, CancellationToken cancellationToken = default) =>
        (await FilterAsync([supplier], target, cancellationToken)).Count == 1;

    public Task<IReadOnlyList<SupplierProfile>> FilterAsync(
        IReadOnlyCollection<SupplierProfile> suppliers,
        ComuneTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return FilterAnyAsync(suppliers, [target], cancellationToken);
    }

    public async Task<IReadOnlyList<SupplierProfile>> FilterAnyAsync(
        IReadOnlyCollection<SupplierProfile> suppliers,
        IReadOnlyCollection<ComuneTarget> targets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(suppliers);
        ArgumentNullException.ThrowIfNull(targets);

        var relevantTargets = targets.Where(target => !target.IsEmpty).ToList();
        if (relevantTargets.Count == 0 || suppliers.Count == 0)
            return [];

        var legacy = suppliers.ToDictionary(s => s.OrgId, s => ReadStrings(s.ComuniJson));
        var areasEnabled = featureFlags.IsEnabled(FeatureFlags.SupplierCoverageAreas);
        var givenCodes = relevantTargets.Select(target => ComuneRules.NormalizeIstatCode(target.IstatCode)).OfType<string>();

        var identifiers = legacy.Values.SelectMany(values => values)
            .Concat(relevantTargets.Select(target => target.Name).OfType<string>())
            .Concat(areasEnabled ? givenCodes : []);
        var resolved = await directory.ResolveAsync(identifiers, cancellationToken);
        var targetComuni = relevantTargets
            .Select(target => (Target: target, Code: ComuneRules.NormalizeIstatCode(target.IstatCode)
                ?? (target.Name is { } text && resolved.TryGetValue(text.Trim(), out var comune) ? comune.IstatCode : null)))
            .ToList();
        var targetCodes = targetComuni.Select(place => place.Code).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var targetNames = relevantTargets.Select(target => ComuneNames.Normalize(target.Name))
            .Where(name => name.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        var places = areasEnabled
            ? targetComuni.Select(place => Locate(place.Target, place.Code, resolved)).ToList()
            : [];

        return suppliers.Where(supplier =>
        {
            var written = legacy[supplier.OrgId];
            var chosen = ReadStrings(supplier.ComuneIstatCodesJson);
            return chosen.Any(targetCodes.Contains)
                   || written.Any(entry => Covers(entry, targetCodes, targetNames, resolved))
                   || (areasEnabled && CoversByArea(supplier, places));
        }).ToList();
    }

    private sealed record Place(string? RegionIstatCode, ComuneCentre? Position);

    private static Place Locate(ComuneTarget target, string? code, IReadOnlyDictionary<string, Comune> resolved)
    {
        var comune = code is not null && resolved.TryGetValue(code, out var byCode) ? byCode
            : target.Name is { } text && resolved.TryGetValue(text.Trim(), out var byName) ? byName
            : null;
        ComuneCentre? position = target is { Latitude: { } latitude, Longitude: { } longitude }
            ? new ComuneCentre(latitude, longitude)
            : ComuneCentroids.TryGet(code ?? comune?.IstatCode, out var centre) ? centre : null;
        return new Place(comune?.RegionIstatCode, position);
    }

    private static bool CoversByArea(SupplierProfile supplier, IReadOnlyList<Place> places)
    {
        if (places.Count == 0)
            return false;

        var regions = SupplierCoverageAreas.ReadRegions(supplier.RegionIstatCodesJson);
        if (regions.Count > 0 && places.Any(place => place.RegionIstatCode is { } region && regions.Contains(region, StringComparer.Ordinal)))
            return true;

        foreach (var area in SupplierCoverageAreas.ReadRadiusAreas(supplier.RadiusAreasJson))
        {
            if (!ComuneCentroids.TryGet(area.ComuneIstatCode, out var centre))
                continue;

            if (places.Any(place => place.Position is { } position
                    && SupplierCoverageAreas.DistanceKm(centre.Latitude, centre.Longitude, position.Latitude, position.Longitude) <= area.RadiusKm))
                return true;
        }

        return false;
    }

    private static bool Covers(
        string entry,
        HashSet<string> targetCodes,
        HashSet<string> targetNames,
        IReadOnlyDictionary<string, Comune> resolved)
    {
        var trimmed = entry.Trim();
        var code = ComuneRules.IsIstatCode(trimmed) ? trimmed : resolved.GetValueOrDefault(trimmed)?.IstatCode;
        return (code is not null && targetCodes.Contains(code)) || targetNames.Contains(ComuneNames.Normalize(entry));
    }

    internal static IReadOnlyList<string> ReadStrings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return [];

            return document.RootElement.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
