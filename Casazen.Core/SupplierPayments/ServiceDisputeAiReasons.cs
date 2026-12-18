using System.Text.Json;

namespace Casazen.Core.SupplierPayments;

public sealed record ServiceDisputeAiReasons(IReadOnlyList<string> Italian, IReadOnlyList<string> English)
{
    public static ServiceDisputeAiReasons Empty { get; } = new([], []);

    public string Write() => JsonSerializer.Serialize(new Stored(Italian.ToList(), English.ToList()));

    // The first assessments stored a plain list of Italian reasons; they are still read as such.
    public static ServiceDisputeAiReasons Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Empty;

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind switch
            {
                JsonValueKind.Array => new ServiceDisputeAiReasons(Strings(document.RootElement), []),
                JsonValueKind.Object => new ServiceDisputeAiReasons(
                    document.RootElement.TryGetProperty("it", out var it) ? Strings(it) : [],
                    document.RootElement.TryGetProperty("en", out var en) ? Strings(en) : []),
                _ => Empty,
            };
        }
        catch (JsonException)
        {
            return Empty;
        }
    }

    private static List<string> Strings(JsonElement element) =>
        element.ValueKind == JsonValueKind.Array
            ? element.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
            : [];

    private sealed record Stored(
        [property: System.Text.Json.Serialization.JsonPropertyName("it")] List<string> It,
        [property: System.Text.Json.Serialization.JsonPropertyName("en")] List<string> En);
}
