using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Casazen.Core.Agents.Models;

public sealed partial class AgentJsonSchema
{
    /// <summary>
    /// The schema in the notation of TypeScript, about a third as long, for a model that has to write a value of it. It says less than the schema: what the model writes is still checked
    /// with <see cref="Validate"/>.
    /// </summary>
    public string Outline() => OutlineOf(Root, 0);

    private string OutlineOf(JsonElement schema, int depth)
    {
        if (schema.ValueKind != JsonValueKind.Object || depth > MaxDepth)
            return "any";
        if (schema.TryGetProperty("$ref", out var reference))
            return OutlineOf(Resolve(reference.GetString()!), depth + 1);
        if (schema.TryGetProperty("enum", out var values))
            return Joined(values.EnumerateArray().Where(value => value.ValueKind != JsonValueKind.Null).Select(value => value.GetRawText()));
        if (schema.TryGetProperty("const", out var constant))
            return constant.GetRawText();
        foreach (var combiner in new[] { "anyOf", "oneOf" })
        {
            if (schema.TryGetProperty(combiner, out var branches))
                return Joined(branches.EnumerateArray().Select(branch => OutlineOf(branch, depth + 1)).Where(branch => branch.Length > 0));
        }

        return Joined(TypesOf(schema).Where(type => type != "null").Select(type => type switch
        {
            "object" => ObjectOf(schema, depth),
            "array" => ArrayOf(schema, depth),
            "string" => StringOf(schema),
            _ => type + Range(schema, "minimum", "maximum"),
        }));
    }

    private string ObjectOf(JsonElement schema, int depth)
    {
        if (!schema.TryGetProperty("properties", out var properties))
            return "object";

        var required = schema.TryGetProperty("required", out var names) ? names.EnumerateArray().Select(name => name.GetString()!).ToHashSet(StringComparer.Ordinal) : [];
        var text = new StringBuilder("{");
        foreach (var member in properties.EnumerateObject())
        {
            text.Append(text.Length > 1 ? ", " : string.Empty).Append(member.Name).Append(required.Contains(member.Name) ? ": " : "?: ").Append(OutlineOf(member.Value, depth + 1));
            if (member.Value.ValueKind == JsonValueKind.Object && member.Value.TryGetProperty("description", out var description))
                text.Append(CultureInfo.InvariantCulture, $" /*{description.GetString()!.TrimEnd('.')}*/");
        }

        return text.Append('}').ToString();
    }

    private string ArrayOf(JsonElement schema, int depth)
    {
        var item = schema.TryGetProperty("items", out var items) ? OutlineOf(items, depth + 1) : "any";
        return (item.Contains('|', StringComparison.Ordinal) && !item.StartsWith('{') ? $"({item})[]" : $"{item}[]") + Range(schema, "minItems", "maxItems");
    }

    private static string StringOf(JsonElement schema) =>
        schema.TryGetProperty("format", out var format) ? format.GetString()!
        : schema.TryGetProperty("pattern", out var pattern) ? $"string {pattern.GetString()}"
        : "string" + (Bound(schema, "maxLength") is { } longest ? string.Create(CultureInfo.InvariantCulture, $" ≤{longest}") : string.Empty);

    private static string Range(JsonElement schema, string least, string most)
    {
        var from = schema.TryGetProperty(least, out var low) ? low.GetRawText() : null;
        var to = schema.TryGetProperty(most, out var high) ? high.GetRawText() : null;
        return (from, to) switch
        {
            (null, null) => string.Empty,
            (null, _) => $" ≤{to}",
            (_, null) => from == "0" ? string.Empty : $" ≥{from}",
            _ => $" {from}..{to}",
        };
    }

    private static IEnumerable<string> TypesOf(JsonElement schema) => !schema.TryGetProperty("type", out var type) ? [schema.TryGetProperty("properties", out _) ? "object" : "any"]
        : type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(item => item.GetString()!)
        : [type.GetString()!];

    private static string Joined(IEnumerable<string> parts) => string.Join('|', parts.Distinct(StringComparer.Ordinal));
}
