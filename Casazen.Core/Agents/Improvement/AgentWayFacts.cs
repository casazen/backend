using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Improvement;

/// <summary>
/// What a decision can rest on in something the agent read. Codes, answers and texts count for what they say, numbers and days for where they fall, identifiers and names only for being
/// there: a different one is another case of the same kind, unless the instructions speak of it.
/// </summary>
internal sealed partial class AgentWayFacts
{
    private const int MarkLength = 16;
    private const int ShortestMention = 3;

    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase) { "address", "city", "reference", "bookingCode", "url", "link" };

    private readonly string _instructions;
    private readonly DateTime _now;
    private readonly Dictionary<string, AgentWayRange> _ranges = new(StringComparer.Ordinal);

    private AgentWayFacts(string instructions, DateTime now) => (_instructions, _now) = (instructions, now);

    /// <summary>The fingerprint of everything that is one thing or another.</summary>
    public string Mark { get; private set; } = string.Empty;

    public IReadOnlyDictionary<string, AgentWayRange> Ranges => _ranges;

    /// <param name="place">Where it was read: the ranges of two answers are never mixed.</param>
    public static AgentWayFacts Of(JsonElement value, string place, string instructions, DateTime now)
    {
        var facts = new AgentWayFacts(instructions, now);
        facts.Mark = facts.MarkOf(value, place, string.Empty);
        return facts;
    }

    public bool FitsIn(IReadOnlyDictionary<string, AgentWayRange> known) =>
        _ranges.All(range => known.TryGetValue(range.Key, out var seen) && range.Value.From >= seen.From && range.Value.To <= seen.To);

    public static bool IsId(string text) => Guid.TryParse(text, out _);

    public static bool IsDay(string text) => Day().IsMatch(text);

    private string MarkOf(JsonElement value, string place, string name)
    {
        var said = new List<string>();
        Read(value, place, name, said);
        said.Sort(StringComparer.Ordinal);
        return AgentJson.Fingerprint("way", AgentJson.ToElement(said))[..MarkLength];
    }

    private void Read(JsonElement value, string place, string name, List<string> said)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var member in value.EnumerateObject())
                    Read(member.Value, $"{place}/{member.Name}", member.Name, said);
                break;
            case JsonValueKind.Array:
                Widen($"{place}/#", value.GetArrayLength());
                said.AddRange(value.EnumerateArray().Select(item => $"{place}/*={MarkOf(item, $"{place}/*", name)}").Distinct(StringComparer.Ordinal));
                break;
            case JsonValueKind.Number:
                Widen(place, value.GetDouble());
                said.Add($"{place}:number");
                break;
            case JsonValueKind.String:
                said.Add($"{place}={TokenOf(value.GetString()!, place, name)}");
                break;
            default:
                said.Add($"{place}={value.GetRawText()}");
                break;
        }
    }

    private string TokenOf(string text, string place, string name)
    {
        if (IsDay(text) && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var day))
        {
            Widen(place, Math.Floor((day - _now.Date).TotalDays));
            return ":day";
        }

        var isId = IsId(text);
        var isOnlyWhich = isId || name.EndsWith("name", StringComparison.OrdinalIgnoreCase) || Names.Contains(name);
        return isOnlyWhich && !(text.Length >= ShortestMention && _instructions.Contains(text, StringComparison.OrdinalIgnoreCase)) ? isId ? ":id" : ":name" : text;
    }

    private void Widen(string place, double value) =>
        _ranges[place] = _ranges.TryGetValue(place, out var seen) ? new AgentWayRange(Math.Min(seen.From, value), Math.Max(seen.To, value)) : new AgentWayRange(value, value);

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}(?:T[\d:.]+(?:Z|[+-]\d{2}:\d{2})?)?$")]
    private static partial Regex Day();
}
