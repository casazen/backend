using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Casazen.Core.Agents.Models;

/// <summary>
/// The part of JSON Schema that the agent tools and the structured answers use. A keyword outside that part is refused by <see cref="Parse"/>, because a
/// constraint that is silently ignored would let through what its author meant to stop. The errors carry a path and a code, never the value.
/// </summary>
public sealed partial class AgentJsonSchema
{
    public const int MaxErrors = 20;

    private const int MaxDepth = 64;

    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly HashSet<string> Types = new(StringComparer.Ordinal) { "object", "array", "string", "number", "integer", "boolean", "null" };

    private static readonly HashSet<string> Formats = new(StringComparer.Ordinal) { "date", "date-time", "time", "uuid", "email", "uri" };

    private static readonly HashSet<string> Annotations = new(StringComparer.Ordinal)
    {
        "$schema", "$id", "$comment", "title", "description", "default", "examples", "deprecated", "readOnly", "writeOnly",
    };

    private static readonly string[] DateTimeFormats = ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mmK"];

    private static readonly string[] TimeFormats = ["HH:mm", "HH:mm:ss"];

    private readonly Dictionary<string, Regex> _patterns = new(StringComparer.Ordinal);

    private AgentJsonSchema(JsonElement root)
    {
        Root = root;
        CheckSchema(root, "#", 0);
    }

    public JsonElement Root { get; }

    /// <exception cref="JsonException">The text is not JSON, or it is not a schema this class can enforce in full.</exception>
    public static AgentJsonSchema Parse(string schema)
    {
        if (string.IsNullOrWhiteSpace(schema))
            throw new JsonException("The schema is empty.");

        using var document = JsonDocument.Parse(schema);
        return new AgentJsonSchema(document.RootElement.Clone());
    }

    public IReadOnlyList<string> Validate(JsonElement value)
    {
        var errors = new List<string>();
        Check(Root, value, "$", 0, errors);
        return errors;
    }

    public bool IsValid(JsonElement value) => Validate(value).Count == 0;

    /// <summary>The value with only the members the schema names, at every level. It does not validate.</summary>
    public JsonElement KeepDeclared(JsonElement value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteDeclared(writer, value, Expand([Root], 0), 0);

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    private void WriteDeclared(Utf8JsonWriter writer, JsonElement value, IReadOnlyList<JsonElement> schemas, int depth)
    {
        if (depth > MaxDepth)
        {
            writer.WriteNullValue();
            return;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            var items = Expand(schemas.Where(schema => schema.TryGetProperty("items", out _)).Select(schema => schema.GetProperty("items")), depth);
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray())
                WriteDeclared(writer, item, items, depth + 1);
            writer.WriteEndArray();
            return;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            value.WriteTo(writer);
            return;
        }

        writer.WriteStartObject();
        foreach (var name in value.EnumerateObject().Select(member => member.Name).Distinct(StringComparer.Ordinal))
        {
            var declared = schemas.SelectMany(schema => MemberSchemas(schema, name)).ToList();
            if (declared.Count == 0)
                continue;

            writer.WritePropertyName(name);
            WriteDeclared(writer, value.GetProperty(name), Expand(declared, depth), depth + 1);
        }

        writer.WriteEndObject();
    }

    private static IEnumerable<JsonElement> MemberSchemas(JsonElement schema, string name)
    {
        if (schema.TryGetProperty("properties", out var properties) && properties.TryGetProperty(name, out var member))
            yield return member;
        else if (schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.Object)
            yield return additional;
    }

    private List<JsonElement> Expand(IEnumerable<JsonElement> schemas, int depth)
    {
        var expanded = new List<JsonElement>();
        foreach (var schema in schemas)
        {
            if (schema.ValueKind != JsonValueKind.Object || depth > MaxDepth)
                continue;

            expanded.Add(schema);
            if (schema.TryGetProperty("$ref", out var reference))
                expanded.AddRange(Expand([Resolve(reference.GetString()!)], depth + 1));
            foreach (var combiner in new[] { "allOf", "anyOf", "oneOf" })
            {
                if (schema.TryGetProperty(combiner, out var branches))
                    expanded.AddRange(Expand(branches.EnumerateArray(), depth + 1));
            }
        }

        return expanded;
    }

    private void Check(JsonElement schema, JsonElement value, string path, int depth, List<string> errors)
    {
        if (schema.ValueKind == JsonValueKind.True)
            return;
        if (schema.ValueKind == JsonValueKind.False)
        {
            Add(errors, path, "not_allowed");
            return;
        }

        if (value.ValueKind == JsonValueKind.Undefined)
        {
            Add(errors, path, "type");
            return;
        }

        if (depth > MaxDepth)
        {
            Add(errors, path, "depth");
            return;
        }

        if (schema.TryGetProperty("type", out var type) && !MatchesType(type, value))
        {
            Add(errors, path, "type");
            return;
        }

        if (schema.TryGetProperty("$ref", out var reference))
            Check(Resolve(reference.GetString()!), value, path, depth + 1, errors);
        if (schema.TryGetProperty("const", out var constant) && !JsonElement.DeepEquals(constant, value))
            Add(errors, path, "const");
        if (schema.TryGetProperty("enum", out var allowed) && !allowed.EnumerateArray().Any(item => JsonElement.DeepEquals(item, value)))
            Add(errors, path, "enum");

        CheckCombiners(schema, value, path, depth, errors);

        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                CheckObject(schema, value, path, depth, errors);
                break;
            case JsonValueKind.Array:
                CheckArray(schema, value, path, depth, errors);
                break;
            case JsonValueKind.String:
                CheckString(schema, value.GetString()!, path, errors);
                break;
            case JsonValueKind.Number:
                CheckNumber(schema, value, path, errors);
                break;
        }
    }

    private void CheckCombiners(JsonElement schema, JsonElement value, string path, int depth, List<string> errors)
    {
        if (schema.TryGetProperty("allOf", out var all))
        {
            foreach (var branch in all.EnumerateArray())
                Check(branch, value, path, depth + 1, errors);
        }

        if (schema.TryGetProperty("anyOf", out var any) && !any.EnumerateArray().Any(branch => Matches(branch, value, depth)))
            Add(errors, path, "any_of");
        if (schema.TryGetProperty("oneOf", out var one) && one.EnumerateArray().Count(branch => Matches(branch, value, depth)) != 1)
            Add(errors, path, "one_of");
        if (schema.TryGetProperty("not", out var not) && Matches(not, value, depth))
            Add(errors, path, "not");
    }

    private bool Matches(JsonElement schema, JsonElement value, int depth)
    {
        var errors = new List<string>();
        Check(schema, value, "$", depth + 1, errors);
        return errors.Count == 0;
    }

    private void CheckObject(JsonElement schema, JsonElement value, string path, int depth, List<string> errors)
    {
        if (schema.TryGetProperty("required", out var required))
        {
            foreach (var name in required.EnumerateArray().Select(item => item.GetString()!))
            {
                if (!value.TryGetProperty(name, out _))
                    Add(errors, $"{path}.{name}", "required");
            }
        }

        var hasProperties = schema.TryGetProperty("properties", out var properties);
        var hasAdditional = schema.TryGetProperty("additionalProperties", out var additional);
        var count = 0;
        foreach (var member in value.EnumerateObject())
        {
            count++;
            if (hasProperties && properties.TryGetProperty(member.Name, out var memberSchema))
                Check(memberSchema, member.Value, $"{path}.{member.Name}", depth + 1, errors);
            else if (hasAdditional && additional.ValueKind == JsonValueKind.False)
                Add(errors, path, "unexpected_member");
            else if (hasAdditional)
                Check(additional, member.Value, $"{path}.*", depth + 1, errors);
        }

        if (Bound(schema, "minProperties") is { } min && count < min)
            Add(errors, path, "min_members");
        if (Bound(schema, "maxProperties") is { } max && count > max)
            Add(errors, path, "max_members");
    }

    private void CheckArray(JsonElement schema, JsonElement value, string path, int depth, List<string> errors)
    {
        var length = value.GetArrayLength();
        if (Bound(schema, "minItems") is { } min && length < min)
            Add(errors, path, "min_items");
        if (Bound(schema, "maxItems") is { } max && length > max)
        {
            Add(errors, path, "max_items");
            return;
        }

        if (schema.TryGetProperty("uniqueItems", out var unique) && unique.ValueKind == JsonValueKind.True)
        {
            var seen = new List<JsonElement>(length);
            foreach (var item in value.EnumerateArray())
            {
                if (seen.Exists(other => JsonElement.DeepEquals(other, item)))
                {
                    Add(errors, path, "unique_items");
                    break;
                }

                seen.Add(item);
            }
        }

        if (!schema.TryGetProperty("items", out var items))
            return;

        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            if (errors.Count >= MaxErrors)
                return;

            Check(items, item, $"{path}[{index.ToString(CultureInfo.InvariantCulture)}]", depth + 1, errors);
            index++;
        }
    }

    private void CheckString(JsonElement schema, string value, string path, List<string> errors)
    {
        var min = Bound(schema, "minLength");
        var max = Bound(schema, "maxLength");
        if (min is not null || max is not null)
        {
            var length = value.EnumerateRunes().Count();
            if (length < min)
                Add(errors, path, "min_length");
            if (length > max)
                Add(errors, path, "max_length");
        }

        if (schema.TryGetProperty("pattern", out var pattern) && !MatchesPattern(_patterns[pattern.GetString()!], value))
            Add(errors, path, "pattern");
        if (schema.TryGetProperty("format", out var format) && !MatchesFormat(format.GetString()!, value))
            Add(errors, path, "format");
    }

    private static void CheckNumber(JsonElement schema, JsonElement value, string path, List<string> errors)
    {
        if (schema.TryGetProperty("minimum", out var min) && Compare(value, min) < 0)
            Add(errors, path, "minimum");
        if (schema.TryGetProperty("maximum", out var max) && Compare(value, max) > 0)
            Add(errors, path, "maximum");
        if (schema.TryGetProperty("exclusiveMinimum", out var above) && Compare(value, above) <= 0)
            Add(errors, path, "minimum");
        if (schema.TryGetProperty("exclusiveMaximum", out var below) && Compare(value, below) >= 0)
            Add(errors, path, "maximum");
        if (schema.TryGetProperty("multipleOf", out var step)
            && !(value.TryGetDecimal(out var number) && number % step.GetDecimal() == 0))
            Add(errors, path, "multiple_of");
    }

    private static int Compare(JsonElement left, JsonElement right) =>
        left.TryGetDecimal(out var exactLeft) && right.TryGetDecimal(out var exactRight)
            ? exactLeft.CompareTo(exactRight)
            : left.GetDouble().CompareTo(right.GetDouble());

    private static bool MatchesType(JsonElement type, JsonElement value) =>
        type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Any(item => MatchesType(item.GetString()!, value))
            : MatchesType(type.GetString()!, value);

    private static bool MatchesType(string type, JsonElement value) => type switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        "integer" => value.ValueKind == JsonValueKind.Number
            && (value.TryGetDecimal(out var number) ? decimal.Truncate(number) == number : double.IsInteger(value.GetDouble())),
        _ => value.ValueKind == JsonValueKind.Number,
    };

    private static bool MatchesPattern(Regex pattern, string value)
    {
        try
        {
            return pattern.IsMatch(value);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool MatchesFormat(string format, string value) => format switch
    {
        "date" => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        "date-time" => DateTimeOffset.TryParseExact(value, DateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _),
        "time" => TimeOnly.TryParseExact(value, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        "uuid" => Guid.TryParseExact(value, "D", out _),
        "email" => System.Net.Mail.MailAddress.TryCreate(value, out var address) && string.Equals(address.Address, value, StringComparison.Ordinal),
        _ => Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp),
    };

    private static long? Bound(JsonElement schema, string keyword) =>
        schema.TryGetProperty(keyword, out var bound) ? bound.GetInt64() : null;

    private static void Add(List<string> errors, string path, string code)
    {
        if (errors.Count < MaxErrors)
            errors.Add($"{path}: {code}");
    }

    private JsonElement Resolve(string reference)
    {
        if (reference == "#")
            return Root;

        var parts = reference.Split('/');
        return parts is ["#", "$defs" or "definitions", var name]
               && Root.TryGetProperty(parts[1], out var definitions)
               && definitions.ValueKind == JsonValueKind.Object
               && definitions.TryGetProperty(name, out var definition)
            ? definition
            : throw new JsonException($"Unknown schema reference {reference}.");
    }

    private void CheckSchema(JsonElement schema, string at, int depth)
    {
        if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return;

        Require(schema.ValueKind == JsonValueKind.Object && depth <= MaxDepth, at);
        foreach (var keyword in schema.EnumerateObject())
            CheckKeyword(keyword.Name, keyword.Value, $"{at}/{keyword.Name}", depth);
    }

    private void CheckKeyword(string keyword, JsonElement value, string at, int depth)
    {
        switch (keyword)
        {
            case "type":
                Require(
                    value.ValueKind == JsonValueKind.Array
                        ? value.GetArrayLength() > 0 && value.EnumerateArray().All(IsType)
                        : IsType(value),
                    at);
                break;
            case "properties" or "$defs" or "definitions":
                Require(value.ValueKind == JsonValueKind.Object, at);
                foreach (var member in value.EnumerateObject())
                    CheckSchema(member.Value, $"{at}/{member.Name}", depth + 1);
                break;
            case "required":
                Require(value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String), at);
                break;
            case "items" or "additionalProperties" or "not":
                CheckSchema(value, at, depth + 1);
                break;
            case "allOf" or "anyOf" or "oneOf":
                Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0, at);
                foreach (var branch in value.EnumerateArray())
                    CheckSchema(branch, at, depth + 1);
                break;
            case "enum":
                Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0, at);
                break;
            case "minLength" or "maxLength" or "minItems" or "maxItems" or "minProperties" or "maxProperties":
                Require(value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var bound) && bound >= 0, at);
                break;
            case "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum":
                Require(value.ValueKind == JsonValueKind.Number, at);
                break;
            case "multipleOf":
                Require(value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var step) && step > 0, at);
                break;
            case "uniqueItems":
                Require(value.ValueKind is JsonValueKind.True or JsonValueKind.False, at);
                break;
            case "pattern":
                Require(value.ValueKind == JsonValueKind.String, at);
                _patterns[value.GetString()!] = CompilePattern(value.GetString()!, at);
                break;
            case "format":
                Require(value.ValueKind == JsonValueKind.String && Formats.Contains(value.GetString()!), at);
                break;
            case "$ref":
                Require(value.ValueKind == JsonValueKind.String, at);
                Resolve(value.GetString()!);
                break;
            case "const":
                break;
            default:
                Require(Annotations.Contains(keyword) || keyword.StartsWith("x-", StringComparison.Ordinal), at);
                break;
        }
    }

    private static bool IsType(JsonElement value) => value.ValueKind == JsonValueKind.String && Types.Contains(value.GetString()!);

    private static void Require(bool condition, string at)
    {
        if (!condition)
            throw new JsonException($"The schema keyword at {at} is not supported.");
    }

    private static Regex CompilePattern(string pattern, string at)
    {
        try
        {
            return new Regex(ToDotNet(pattern), RegexOptions.CultureInvariant, PatternTimeout);
        }
        catch (ArgumentException)
        {
            throw new JsonException($"The schema pattern at {at} is not valid.");
        }
    }

    // In .NET "$" also matches before a final line break, and \d and \w take the digits and letters of every script. A schema means neither.
    private static string ToDotNet(string pattern)
    {
        var converted = new StringBuilder(pattern.Length + 8);
        var inClass = false;
        for (var i = 0; i < pattern.Length; i++)
        {
            var character = pattern[i];
            if (character == '\\' && i + 1 < pattern.Length)
            {
                var escaped = pattern[++i];
                converted.Append(escaped switch
                {
                    'd' => inClass ? "0-9" : "[0-9]",
                    'w' => inClass ? "A-Za-z0-9_" : "[A-Za-z0-9_]",
                    _ => $"\\{escaped}",
                });
                continue;
            }

            if (character == '[')
                inClass = true;
            else if (character == ']')
                inClass = false;

            converted.Append(character == '$' && !inClass ? @"\z" : character.ToString());
        }

        return converted.ToString();
    }
}
