using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Casazen.Core.Agents.Models;

public sealed partial class AgentJsonSchema
{
    /// <summary>
    /// The value written the way the schema wants it, where there is only one way to understand it: a name in another case, a single item in the place of a list, a number between quotes,
    /// a member left empty or that nobody asked for. What stays wrong is still found by <see cref="Validate"/>: this only saves asking the model again for its spelling.
    /// </summary>
    public JsonElement Fit(JsonElement value) => JsonSerializer.SerializeToElement(FitTo(Root, value, 0));

    private static JsonNode? FitTo(JsonElement schema, JsonElement value, int depth)
    {
        if (schema.ValueKind != JsonValueKind.Object || depth > MaxDepth || value.ValueKind == JsonValueKind.Null)
            return JsonSerializer.SerializeToNode(value);

        var types = TypesOf(schema).ToHashSet(StringComparer.Ordinal);
        if (types.Contains("array"))
        {
            var items = schema.TryGetProperty("items", out var item) ? item : default;
            var values = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Where(one => one.ValueKind != JsonValueKind.Null) : [value];
            return new JsonArray([.. values.Select(one => FitTo(items, one, depth + 1))]);
        }

        return value.ValueKind switch
        {
            JsonValueKind.Object when schema.TryGetProperty("properties", out var declared) => FitMembers(declared, value, depth),
            JsonValueKind.String => FitText(schema, types, value.GetString()!),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False when types.Contains("string") => JsonValue.Create(value.GetRawText()),
            _ => JsonSerializer.SerializeToNode(value),
        };
    }

    private static JsonObject FitMembers(JsonElement declared, JsonElement value, int depth)
    {
        var fitted = new JsonObject();
        foreach (var member in declared.EnumerateObject())
        {
            var written = value.TryGetProperty(member.Name, out var exact)
                ? exact
                : value.EnumerateObject().FirstOrDefault(other => Loose(other.Name) == Loose(member.Name)).Value;
            if (written.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                fitted[member.Name] = FitTo(member.Value, written, depth + 1);
        }

        return fitted;
    }

    private static JsonNode? FitText(JsonElement schema, HashSet<string> types, string text)
    {
        if (schema.TryGetProperty("enum", out var values))
        {
            var known = values.EnumerateArray().Where(one => one.ValueKind == JsonValueKind.String).Select(one => one.GetString()!).ToList();
            return JsonValue.Create(known.Contains(text, StringComparer.Ordinal) ? text : known.Find(one => Loose(one) == Loose(text)) ?? text);
        }

        if (types.Contains("string"))
            return JsonValue.Create(text);
        if (types.Contains("boolean") && bool.TryParse(text, out var yes))
            return JsonValue.Create(yes);
        if ((types.Contains("integer") || types.Contains("number")) && decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
            return JsonValue.Create(number);
        return JsonValue.Create(text);
    }

    private static string Loose(string name) => new([.. name.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant)]);
}
