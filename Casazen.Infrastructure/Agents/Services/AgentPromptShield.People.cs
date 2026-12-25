using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services;

public sealed partial class AgentPromptShield
{
    public static AgentPromptShield From(AgentShieldState? state)
    {
        var shield = new AgentPromptShield();
        if (state is null)
            return shield;

        foreach (var person in state.People)
        {
            shield._names.Add(person.Kind, person.Name, person.OfTheCase);
            shield._people[person.Key] = new PersonNumber(person.Label) { Forms = person.Forms };
        }

        foreach (var (written, placeholder) in state.Placeholders)
            shield._placeholders[written] = placeholder;
        foreach (var (placeholder, original) in state.Originals)
        {
            shield._originals[placeholder] = original;
            if (Written().Match(placeholder) is { Success: true } match && match.Groups["number"] is { Success: true } number)
            {
                var label = match.Groups["label"].Value;
                shield._last[label] = Math.Max(shield._last.GetValueOrDefault(label), int.Parse(number.ValueSpan, CultureInfo.InvariantCulture));
            }
        }

        return shield;
    }

    /// <summary><c>null</c> while no placeholder was given. Only who has one is kept, never everybody the directory knows.</summary>
    public AgentShieldState? Save()
    {
        lock (_gate)
        {
            if (_originals.Count == 0)
                return null;

            var people = _people.Select(row =>
            {
                var person = _names.Of(row.Key);
                return new AgentShieldPerson(row.Key, row.Value.Label, row.Value.Forms, person?.Kind ?? AgentPersonKind.Other, person?.Name, person?.OfTheCase ?? false);
            }).ToList();
            return new AgentShieldState(people, new Dictionary<string, string>(_originals, StringComparer.Ordinal), new Dictionary<string, string>(_placeholders, StringComparer.Ordinal));
        }
    }

    /// <summary>A text of the model as somebody reads it: the names are back, and a placeholder that stands for nothing known is a plain word.</summary>
    public string ForPeople(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
            return Readable(text);
    }

    public JsonElement ForPeople(JsonElement value)
    {
        lock (_gate)
        {
            using var readable = JsonDocument.Parse(Rewrite(value, hideNumbers: false, (text, _) => Readable(text), Readable));
            return readable.RootElement.Clone();
        }
    }

    private string Readable(string text) =>
        Written().Replace(text, match =>
        {
            var label = match.Groups["label"].Value.ToLowerInvariant();
            return _originals.GetValueOrDefault($"[{label}{match.Groups["numbers"].Value}]") ?? PlainWord(label);
        });

    // In Italian, the language the model writes to people in, and with the article: «un ospite» fits after any preposition.
    private static string PlainWord(string label) => label switch
    {
        "ospite" => "un ospite",
        "fornitore" => "un fornitore",
        "proprietario" => "un proprietario",
        "prenotazione" => "una prenotazione",
        "email" => "un indirizzo email",
        "tel" => "un numero di telefono",
        "cf" => "un codice fiscale",
        "iban" => "un IBAN",
        "carta" => "una carta",
        "documento" => "un documento",
        "codice" => "un codice",
        "omesso" => "un dato nascosto",
        _ => "una persona",
    };

    [GeneratedRegex(
        @"\[\s?(?<label>ospite|fornitore|proprietario|persona|prenotazione|email|tel|cf|iban|carta|documento|codice|omesso)(?<numbers>(?:_(?<number>\d{1,5})(?:_\d{1,5})?)?)\s?\]",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Written();
}
