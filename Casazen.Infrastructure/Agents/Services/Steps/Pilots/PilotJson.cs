using System.Text.Json;

namespace Casazen.Infrastructure.Agents.Services.Steps.Pilots;

internal static class PilotJson
{
    public static JsonElement? At(this JsonElement from, params ReadOnlySpan<string> path)
    {
        var here = from;
        foreach (var name in path)
        {
            if (here.ValueKind != JsonValueKind.Object || !here.TryGetProperty(name, out here))
                return null;
        }

        return here.ValueKind == JsonValueKind.Null ? null : here;
    }

    public static JsonElement? At(this JsonElement? from, params ReadOnlySpan<string> path) => from is { } value ? value.At(path) : null;

    public static string? TextAt(this JsonElement from, params ReadOnlySpan<string> path) => from.At(path) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    public static string? TextAt(this JsonElement? from, params ReadOnlySpan<string> path) => from is { } value ? value.TextAt(path) : null;

    public static bool IsTrueAt(this JsonElement? from, params ReadOnlySpan<string> path) => from.At(path) is { ValueKind: JsonValueKind.True };

    public static decimal? NumberAt(this JsonElement? from, params ReadOnlySpan<string> path) =>
        from.At(path) is { ValueKind: JsonValueKind.Number } number && number.TryGetDecimal(out var value) ? value : null;

    public static IReadOnlyList<JsonElement?> RowsAt(this JsonElement? from, params ReadOnlySpan<string> path) => from.At(path) is { ValueKind: JsonValueKind.Array } rows ? [.. rows.EnumerateArray()] : [];

    public static IReadOnlyList<string> WordsAt(this JsonElement? from, params ReadOnlySpan<string> path) =>
        [.. from.RowsAt(path).Select(word => word.TextAt()).OfType<string>()];
}
