using System.Text.Json;
using System.Text.RegularExpressions;

namespace Casazen.Core.Agents;

/// <summary>
/// The amounts a tool gives to be quoted. In the member <c>cite</c> of its output each amount has a reference; the AI writes the reference between double braces and the amount is put
/// there by the code, exactly as the service gave it. An amount the AI writes by itself is not accepted: nobody could say where it comes from.
/// </summary>
public static partial class AgentCitations
{
    public const string Member = "cite";

    public const string Hint = "Write each amount only as its reference between double braces, for example {{ref}}, with the references under \"cite\". Never write an amount yourself.";

    /// <summary>For the description of a tool that has them.</summary>
    public const string ByReference = "The amounts are under «cite»: quote them by reference.";

    /// <summary>In its place for who reads the answer with no CasaZen in between: there nobody puts the amounts back, so they are already where they belong.</summary>
    public const string AsGiven = "The amounts are ready to be quoted: write them as they are and never add or round them.";

    public static IReadOnlyDictionary<string, string> Of(IEnumerable<JsonElement> results)
    {
        ArgumentNullException.ThrowIfNull(results);

        var known = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var result in results)
        {
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Object
                || !output.TryGetProperty(Member, out var amounts) || amounts.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (var amount in amounts.EnumerateObject().Where(amount => amount.Value.ValueKind == JsonValueKind.String))
                known[amount.Name] = amount.Value.GetString()!;
        }

        return known;
    }

    /// <summary>The text with the amounts in the place of their references; <c>null</c> when it has a reference nobody gave or an amount of its own.</summary>
    public static string? Write(string text, IReadOnlyDictionary<string, string> known)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(known);

        if (known.Count == 0)
            return text;
        if (Amount().IsMatch(Reference().Replace(text, " ")))
            return null;

        var unknown = false;
        var written = Reference().Replace(text, match =>
        {
            if (known.TryGetValue(match.Groups[1].Value, out var amount))
                return amount;

            unknown = true;
            return string.Empty;
        });
        return unknown ? null : written;
    }

    /// <summary>The same for the values an agent hands to the next steps: a sentence is written, a number has to be one a tool gave.</summary>
    public static JsonElement? Write(JsonElement value, IReadOnlyDictionary<string, string> known, IReadOnlySet<decimal> numbers)
    {
        ArgumentNullException.ThrowIfNull(known);
        ArgumentNullException.ThrowIfNull(numbers);

        if (known.Count == 0)
            return value;

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            if (!Copy(value, writer, known, numbers))
                return null;
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    public static IReadOnlySet<decimal> NumbersIn(IEnumerable<JsonElement> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var found = new HashSet<decimal>();
        foreach (var value in values)
            Collect(value, found);
        return found;
    }

    private static bool Copy(JsonElement value, Utf8JsonWriter writer, IReadOnlyDictionary<string, string> known, IReadOnlySet<decimal> numbers)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var member in value.EnumerateObject())
                {
                    writer.WritePropertyName(member.Name);
                    if (!Copy(member.Value, writer, known, numbers))
                        return false;
                }

                writer.WriteEndObject();
                return true;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                {
                    if (!Copy(item, writer, known, numbers))
                        return false;
                }

                writer.WriteEndArray();
                return true;
            case JsonValueKind.String:
                if (Write(value.GetString()!, known) is not { } text)
                    return false;
                writer.WriteStringValue(text);
                return true;
            case JsonValueKind.Number when !value.TryGetDecimal(out var number) || !numbers.Contains(number):
                return false;
            default:
                value.WriteTo(writer);
                return true;
        }
    }

    private static void Collect(JsonElement value, HashSet<decimal> found)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var member in value.EnumerateObject())
                    Collect(member.Value, found);
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                    Collect(item, found);
                break;
            case JsonValueKind.Number when value.TryGetDecimal(out var number):
                found.Add(number);
                break;
        }
    }

    [GeneratedRegex(@"\{\{\s*([A-Za-z0-9._-]{1,80})\s*\}\}")]
    private static partial Regex Reference();

    // A number next to a currency, with the separators of the thousands, or with cents. A date (05/01/2027), an hour (10:30) and a count of nights are not amounts.
    [GeneratedRegex(
        @"(?:€|\$|£|\b(?:EUR|CHF|USD|GBP)\b)\s*[-+]?\d|\d[\d.,'’ ]*\s*(?:€|\$|£|\b(?:EUR|CHF|USD|GBP|euro|euros|franchi|francs)\b)|\b\d{1,3}(?:[.'’]\d{3})+\b(?![/.-]\d)|(?<![\d.,:/])\d+[.,]\d{2}(?![\d.,:/])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Amount();
}
