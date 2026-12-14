using System.Globalization;
using System.Text.Json;
using Casazen.Core.Enums;

namespace Casazen.Infrastructure.Octorate;

public sealed record AmenityCatalogDifference(PropertyAmenity Amenity, long OctorateId, string? Expected, string? Found);

public sealed record AmenityCatalogComparison(
    int CatalogCount,
    int Sent,
    int Matched,
    IReadOnlyList<AmenityCatalogDifference> Missing,
    IReadOnlyList<AmenityCatalogDifference> Renamed,
    IReadOnlyList<string> ItemFields);

public static class AmenityCatalogCheck
{
    // The id is what the PATCH sends; the name only tells whether that id still stands for the amenity the table meant.
    public static AmenityCatalogComparison? Compare(string body)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var items = OctorateApiClient.Items(document.RootElement).Where(item => item.ValueKind == JsonValueKind.Object).ToList();
            if (items.Count == 0)
                return null;

            var names = new Dictionary<long, string?>();
            foreach (var item in items)
            {
                if (IdOf(item) is long id)
                    names.TryAdd(id, OctorateHttp.StringOf(item, "internalName") ?? OctorateHttp.StringOf(item, "name"));
            }

            var missing = new List<AmenityCatalogDifference>();
            var renamed = new List<AmenityCatalogDifference>();
            var sent = AmenityCatalogMapper.Entries.Where(entry => entry.OctorateId is not null).ToList();
            foreach (var entry in sent)
            {
                var id = entry.OctorateId!.Value;
                if (!names.TryGetValue(id, out var found))
                    missing.Add(new(entry.Amenity, id, entry.OctorateName, null));
                else if (!string.Equals(found?.Trim(), entry.OctorateName?.Trim(), StringComparison.OrdinalIgnoreCase))
                    renamed.Add(new(entry.Amenity, id, entry.OctorateName, found));
            }

            return new AmenityCatalogComparison(
                items.Count,
                sent.Count,
                sent.Count - missing.Count - renamed.Count,
                missing,
                renamed,
                [.. items[0].EnumerateObject().Select(property => property.Name)]);
        }
    }

    private static long? IdOf(JsonElement item)
    {
        if (!item.TryGetProperty("id", out var id))
            return null;
        if (id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number))
            return number;
        return id.ValueKind == JsonValueKind.String && long.TryParse(id.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }
}
