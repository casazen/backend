using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// What leaves the server in a prompt of the agents. Contacts, documents, bank details and access codes are replaced for good
/// (<see cref="AgentPromptPatterns"/>); names and booking codes become numbered placeholders («[ospite_1]») whose originals stay in this object.
/// </summary>
/// <remarks>
/// The model client uses the shield of the current scope (<see cref="Enter"/>), or a new one for each call. Whoever runs a case enters one for its
/// whole length: the numbers stay the same from one call to the next, and only that code can turn the placeholders of a text back (<see cref="Restore(string)"/>).
/// </remarks>
public sealed partial class AgentPromptShield
{
    private static readonly AsyncLocal<AgentPromptShield?> Scope = new();

    private static readonly JsonWriterOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Lock _gate = new();

    private readonly AgentNameMatcher _names = new();

    private readonly Dictionary<string, string> _originals = new(StringComparer.Ordinal);

    private readonly Dictionary<string, string> _placeholders = new(StringComparer.Ordinal);

    private readonly Dictionary<string, PersonNumber> _people = new(StringComparer.Ordinal);

    private readonly Dictionary<string, int> _last = new(StringComparer.Ordinal);

    private readonly HashSet<string> _searched = new(StringComparer.Ordinal);

    public static AgentPromptShield? Current => Scope.Value;

    public static IDisposable Enter(AgentPromptShield shield)
    {
        ArgumentNullException.ThrowIfNull(shield);
        var previous = Scope.Value;
        Scope.Value = shield;
        return new Leave(previous);
    }

    /// <summary>The people of the case at hand: their names are replaced in any case of the letters, even a first name alone.</summary>
    public void Know(IEnumerable<AgentPromptPerson> people) => Add(people, ofTheCase: true);

    internal void KnowFromDirectory(IEnumerable<AgentPromptPerson> people) => Add(people, ofTheCase: false);

    /// <summary>Reads the names out of the members of a JSON text that hold one («guestName»), and returns the words nobody searched in the directory yet.</summary>
    internal IReadOnlyList<string> Learn(IEnumerable<string?> texts)
    {
        lock (_gate)
        {
            var terms = new List<string>();
            foreach (var text in texts.Where(text => !string.IsNullOrWhiteSpace(text)).Select(text => AgentPromptPatterns.WithoutInvisible(text!)))
            {
                var json = TryReadJson(text);
                if (json is not null)
                    LearnNames(json.Value);
                else
                    LearnNames(EmbeddedMember().Matches(text).Select(match => (match.Groups["name"].Value, Unquoted(match.Groups["value"].Value))));

                var readable = json is null ? Decoded(text) : string.Join('\n', Strings(json.Value));
                terms.AddRange(AgentNameMatcher.Terms(AnyPlaceholder().Replace(Hidden(readable), " ")).Where(_searched.Add));
            }

            return terms;
        }
    }

    /// <param name="fromModel">The text is an earlier answer of the model: its own placeholders stay. In any other text a placeholder is a forgery.</param>
    public string Protect(string? text, bool fromModel = false)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        lock (_gate)
        {
            text = AgentPromptPatterns.WithoutInvisible(text);
            return TryReadJson(text) is not { } json
                ? ProtectText(EmbeddedMember().Replace(Decoded(text), HideMember), fromModel)
                : Rewrite(json, hideNumbers: true, (value, member) => ProtectMember(value, member, fromModel));
        }
    }

    public string Restore(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
            return Reversible().Replace(text, match => _originals.GetValueOrDefault(match.Value, match.Value));
    }

    /// <summary>The value with its names back, and the paths of the strings that hold a placeholder nothing can be put back for.</summary>
    public (JsonElement Value, IReadOnlyList<string> Hidden) Restore(JsonElement value)
    {
        lock (_gate)
        {
            var hidden = new List<string>();
            FindHidden(value, "$", hidden);
            using var restored = JsonDocument.Parse(Rewrite(value, hideNumbers: false, (text, _) => Reversible().Replace(Whole(text), match => _originals.GetValueOrDefault(match.Value, match.Value))));
            return (restored.RootElement.Clone(), hidden);
        }
    }

    /// <summary>
    /// The names back in what the model read in a text of somebody we do not know: only those the text really holds, because who writes it could ask for the placeholder
    /// of another person of the case.
    /// </summary>
    internal JsonElement RestoreFrom(JsonElement value, string source)
    {
        lock (_gate)
        {
            using var restored = JsonDocument.Parse(Rewrite(value, hideNumbers: false, (text, _) => Reversible().Replace(text, match =>
                _originals.TryGetValue(match.Value, out var original) && source.Contains(original, StringComparison.OrdinalIgnoreCase) ? original : match.Value)));
            return restored.RootElement.Clone();
        }
    }

    // A small model gives back «[fornitore_1]» without its brackets when it is the whole value.
    private string Whole(string text) => BarePlaceholder().IsMatch(text) && _originals.ContainsKey($"[{text}]") ? $"[{text}]" : text;

    private void Add(IEnumerable<AgentPromptPerson> people, bool ofTheCase)
    {
        ArgumentNullException.ThrowIfNull(people);
        lock (_gate)
        {
            foreach (var person in people)
                _names.Add(person.Kind, person.Name, ofTheCase);
        }
    }

    private void FindHidden(JsonElement value, string path, List<string> hidden)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var member in value.EnumerateObject())
                    FindHidden(member.Value, $"{path}.{member.Name}", hidden);
                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in value.EnumerateArray())
                    FindHidden(item, $"{path}[{(index++).ToString(CultureInfo.InvariantCulture)}]", hidden);
                break;
            case JsonValueKind.String:
                var text = value.GetString()!;
                if (Irreversible().IsMatch(text) || Reversible().Matches(text).Any(match => !_originals.ContainsKey(match.Value)))
                    hidden.Add(path);
                break;
        }
    }

    private string ProtectMember(string value, string? member, bool fromModel)
    {
        if (member is not null)
        {
            if (AgentPromptPatterns.PlaceholderOfMember(member) is { } placeholder)
                return string.IsNullOrWhiteSpace(value) ? value : placeholder;
            // An identifier is what a tool finds the hidden data with: it must come back exactly as it left.
            if (IdentifierMember().IsMatch(member) && Identifier().IsMatch(value))
                return value;
            if (AgentPromptPatterns.Compact(member) == "bookingcode" && !string.IsNullOrWhiteSpace(value))
                return Reversed("prenotazione", value);
        }

        return ProtectText(value, fromModel);
    }

    private string ProtectText(string text, bool fromModel)
    {
        text = AgentPromptPatterns.WithoutInvisible(text);
        text = Reversible().Replace(text, match => fromModel && _originals.ContainsKey(match.Value) ? match.Value : $"({match.Value[1..^1]})");
        text = Between(Opaque(), AgentPromptPatterns.WithoutEmails(text), piece => AgentPromptPatterns.Scrub(BookingCode().Replace(piece, match => HideBookingCode(match.Value))));
        return Between(OpaqueOrPlaceholder(), text, HideNames);
    }

    private string HideBookingCode(string value) =>
        value.Any(char.IsDigit) && value.Any(char.IsLetter) ? Reversed("prenotazione", value) : value;

    private string HideNames(string text)
    {
        var matches = _names.Find(text);
        if (matches.Count == 0)
            return text;

        var hidden = new StringBuilder(text.Length);
        var at = 0;
        foreach (var match in matches)
        {
            hidden.Append(text, at, match.Start - at).Append(PlaceholderOf(match, text[match.Start..match.End]));
            at = match.End;
        }

        return hidden.Append(text, at, text.Length - at).ToString();
    }

    private string PlaceholderOf(AgentNameMatcher.Match match, string written)
    {
        if (!match.IsWholeName && _placeholders.TryGetValue(written, out var known))
            return known;

        // Two people share the word: a placeholder of its own says exactly what was written and picks neither.
        var alone = match.People.Count == 1;
        var kind = match.People.Select(person => person.Kind).Distinct().ToList() is [var only] ? only : AgentPersonKind.Other;
        var name = alone ? match.People[0].Name : written;
        var key = alone ? match.People[0].Key : $"?{written}";
        if (!_people.TryGetValue(key, out var number))
        {
            _people[key] = number = new PersonNumber(NumberedLabel(LabelOf(kind)));
            _originals[$"[{number.Label}]"] = name;
        }

        if (match.IsWholeName)
            return $"[{number.Label}]";

        var placeholder = alone ? $"[{number.Label}_{(++number.Forms).ToString(CultureInfo.InvariantCulture)}]" : $"[{number.Label}]";
        _originals[placeholder] = written;
        _placeholders[written] = placeholder;
        return placeholder;
    }

    private string Reversed(string label, string value)
    {
        var key = $"{label}|{value}";
        if (_placeholders.TryGetValue(key, out var known))
            return known;

        var placeholder = $"[{NumberedLabel(label)}]";
        _placeholders[key] = placeholder;
        _originals[placeholder] = value;
        return placeholder;
    }

    private string NumberedLabel(string label)
    {
        _last[label] = _last.GetValueOrDefault(label) + 1;
        return $"{label}_{_last[label].ToString(CultureInfo.InvariantCulture)}";
    }

    private static string LabelOf(AgentPersonKind kind) => kind switch
    {
        AgentPersonKind.Guest => "ospite",
        AgentPersonKind.Supplier => "fornitore",
        AgentPersonKind.Owner => "proprietario",
        _ => "persona",
    };

    private void LearnNames(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                LearnNames(item);
            return;
        }

        if (value.ValueKind != JsonValueKind.Object)
            return;

        LearnNames(value.EnumerateObject().Where(member => member.Value.ValueKind == JsonValueKind.String).Select(member => (member.Name, member.Value.GetString()!)));
        foreach (var member in value.EnumerateObject())
            LearnNames(member.Value);
    }

    private void LearnNames(IEnumerable<(string Member, string Value)> members)
    {
        string? first = null;
        string? last = null;
        foreach (var (member, value) in members)
        {
            var key = AgentPromptPatterns.Compact(member);
            if (key.EndsWith("firstname", StringComparison.Ordinal))
                first = value;
            else if (key.EndsWith("lastname", StringComparison.Ordinal) || key.EndsWith("surname", StringComparison.Ordinal))
                last = value;
            else if (KindOfMember(key) is { } kind)
                _names.Add(kind, value, ofTheCase: true);

            if (first is null || last is null)
                continue;

            _names.Add(AgentPersonKind.Other, $"{first} {last}", ofTheCase: true);
            first = last = null;
        }

        _names.Add(AgentPersonKind.Other, first ?? last, ofTheCase: true);
    }

    private static AgentPersonKind? KindOfMember(string key)
    {
        if (key.EndsWith("guestname", StringComparison.Ordinal) || key.EndsWith("guestfullname", StringComparison.Ordinal))
            return AgentPersonKind.Guest;
        if (key.EndsWith("suppliername", StringComparison.Ordinal) || key.EndsWith("legalname", StringComparison.Ordinal) || key.EndsWith("companyname", StringComparison.Ordinal))
            return AgentPersonKind.Supplier;
        if (key.EndsWith("ownername", StringComparison.Ordinal))
            return AgentPersonKind.Owner;

        return key is "fullname" or "personname" or "customername" or "contactname" or "holdername" or "sendername" or "recipientname" or "authorname"
            ? AgentPersonKind.Other
            : null;
    }

    private static string HideMember(Match match)
    {
        var value = match.Groups["value"];
        return AgentPromptPatterns.PlaceholderOfMember(match.Groups["name"].Value) is { } placeholder && value.Value.Length > 2
            ? string.Concat(match.Value.AsSpan(0, value.Index - match.Index), $"\"{placeholder}\"")
            : match.Value;
    }

    private static string Unquoted(string value) => value.StartsWith('"') ? Decoded(value[1..^1]) : value;

    private static string Hidden(string text) => Between(Opaque(), AgentPromptPatterns.WithoutEmails(text), AgentPromptPatterns.Scrub);

    // JSON pasted inside a sentence keeps its escapes: «D\u0027Angelo» and «\nMaria» would not be recognized as names.
    private static string Decoded(string text) =>
        text.Contains('\\', StringComparison.Ordinal)
            ? EscapedBreak().Replace(
                EscapedCharacter().Replace(text, match =>
                {
                    var character = (char)int.Parse(match.Groups[1].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    return char.IsLetter(character) || character is '\'' or '&' ? character.ToString() : match.Value;
                }),
                "$0 ")
            : text;

    private static string Between(Regex kept, string text, Func<string, string> change)
    {
        var changed = new StringBuilder(text.Length);
        var at = 0;
        foreach (Match match in kept.Matches(text))
        {
            if (match.Index > at)
                changed.Append(change(text[at..match.Index]));
            changed.Append(match.Value);
            at = match.Index + match.Length;
        }

        return at == 0 ? change(text) : at < text.Length ? changed.Append(change(text[at..])).ToString() : changed.ToString();
    }

    private static JsonElement? TryReadJson(string text) =>
        text.AsSpan().TrimStart() is ['{' or '[', ..] && StrictJson.TryRead(text, out var value) ? value : null;

    private static IEnumerable<string> Strings(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => [AgentPromptPatterns.WithoutInvisible(value.GetString()!)],
        JsonValueKind.Array => value.EnumerateArray().SelectMany(Strings),
        JsonValueKind.Object => value.EnumerateObject().SelectMany(member => Strings(member.Value)),
        _ => [],
    };

    private static string Rewrite(JsonElement value, bool hideNumbers, Func<string, string?, string> change, Func<string, string>? rename = null)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, Compact))
            Rewrite(writer, value, null, hideNumbers, change, rename);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void Rewrite(Utf8JsonWriter writer, JsonElement value, string? member, bool hideNumbers, Func<string, string?, string> change, Func<string, string>? rename)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var item in value.EnumerateObject())
                {
                    writer.WritePropertyName(rename?.Invoke(item.Name) ?? item.Name);
                    Rewrite(writer, item.Value, item.Name, hideNumbers, change, rename);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                    Rewrite(writer, item, member, hideNumbers, change, rename);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(change(value.GetString()!, member));
                break;
            case JsonValueKind.Number when hideNumbers && member is not null && AgentPromptPatterns.PlaceholderOfMember(member) is not null:
                writer.WriteStringValue(change(value.GetRawText(), member));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    [GeneratedRegex(@"\[(?:ospite|fornitore|proprietario|persona|prenotazione)_\d{1,5}(?:_\d{1,5})?\]", RegexOptions.CultureInvariant)]
    private static partial Regex Reversible();

    [GeneratedRegex(@"^(?:ospite|fornitore|proprietario|persona|prenotazione)_\d{1,5}(?:_\d{1,5})?$", RegexOptions.CultureInvariant)]
    private static partial Regex BarePlaceholder();

    [GeneratedRegex(@"\[(?:email|tel|cf|iban|carta|documento|codice|omesso)\]", RegexOptions.CultureInvariant)]
    private static partial Regex Irreversible();

    [GeneratedRegex(@"\[(?:(?:ospite|fornitore|proprietario|persona|prenotazione)_\d{1,5}(?:_\d{1,5})?|email|tel|cf|iban|carta|documento|codice|omesso)\]", RegexOptions.CultureInvariant)]
    private static partial Regex AnyPlaceholder();

    private const string OpaquePattern =
        @"(?<![0-9A-Za-z])[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}(?![0-9A-Za-z])|(?<!\d)\d{4}-\d{2}-\d{2}(?:T\d{2}:\d{2}(?::\d{2}(?:\.\d{1,7})?)?(?:Z|[+-]\d{2}:\d{2})?)?(?!\d)";

    [GeneratedRegex(OpaquePattern, RegexOptions.CultureInvariant)]
    private static partial Regex Opaque();

    [GeneratedRegex(
        OpaquePattern + @"|\[(?:(?:ospite|fornitore|proprietario|persona|prenotazione)_\d{1,5}(?:_\d{1,5})?|email|tel|cf|iban|carta|documento|codice|omesso)\]",
        RegexOptions.CultureInvariant)]
    private static partial Regex OpaqueOrPlaceholder();

    [GeneratedRegex(@"(?<![0-9A-Za-z\-])[0-9A-HJKMNP-TV-Z]{5}-[0-9A-HJKMNP-TV-Z]{5}(?![0-9A-Za-z\-])", RegexOptions.CultureInvariant)]
    private static partial Regex BookingCode();

    [GeneratedRegex(@"""(?<name>[A-Za-z_][\w\-]{0,60})""\s*:\s*(?<value>""(?:[^""\\]|\\.)*""|-?\d[\d.]*)", RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedMember();

    [GeneratedRegex(@"(?:Ids?|_ids?|^ids?)$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierMember();

    [GeneratedRegex(@"^[A-Za-z0-9_.:\-]{1,80}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    [GeneratedRegex(@"\\u([0-9a-fA-F]{4})", RegexOptions.CultureInvariant)]
    private static partial Regex EscapedCharacter();

    [GeneratedRegex(@"\\[nrt](?=\p{L})", RegexOptions.CultureInvariant)]
    private static partial Regex EscapedBreak();

    private sealed class PersonNumber(string label)
    {
        public string Label { get; } = label;

        public int Forms { get; set; } = 1;
    }

    private sealed class Leave(AgentPromptShield? previous) : IDisposable
    {
        public void Dispose() => Scope.Value = previous;
    }
}
