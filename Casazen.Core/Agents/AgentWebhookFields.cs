using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents;

/// <summary>What a flow reads of a call that comes from outside: the members it declared, when they hold a plain value. All the rest is dropped before anything is saved.</summary>
public static partial class AgentWebhookFields
{
    /// <summary>Where the steps find the fields, next to what the steps before returned. No step can be called like this.</summary>
    public const string OutputKey = "@webhook";

    public const string BookingId = "bookingId";
    public const string PropertyId = "propertyId";
    public const int MaxFields = 20;
    public const int MaxTextLength = 300;

    private const int MaxNumberLength = 30;

    public static bool AreValid(IReadOnlyList<string> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        return fields.Count <= MaxFields && fields.All(field => Name().IsMatch(field)) && fields.Distinct(StringComparer.Ordinal).Count() == fields.Count;
    }

    public static JsonElement Read(JsonElement body, IReadOnlyList<string> declared)
    {
        ArgumentNullException.ThrowIfNull(declared);

        var values = new Dictionary<string, JsonElement?>(StringComparer.Ordinal);
        foreach (var name in declared)
            values[name] = body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) ? Plain(value) : null;
        return AgentJson.ToElement(values);
    }

    public static JsonElement Empty(IReadOnlyList<string> declared) => Read(AgentJson.Empty, declared);

    public static Guid? IdOf(JsonElement fields, string name) =>
        fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id) ? id : null;

    private static JsonElement? Plain(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => AgentJson.ToElement(Clean(value.GetString()!)),
        JsonValueKind.Number when value.GetRawText().Length <= MaxNumberLength => value.Clone(),
        JsonValueKind.True or JsonValueKind.False => value.Clone(),
        _ => null,
    };

    // A stranger wrote it and an agent may read it: one short line, with nothing hidden in it.
    private static string Clean(string text)
    {
        var line = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (line.Length + rune.Utf16SequenceLength > MaxTextLength)
                break;
            line.Append(Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.PrivateUse ? " " : rune.ToString());
        }

        return line.ToString().Trim();
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]{0,59}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Name();
}
