using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Improvement;

/// <summary>
/// Where the values of an input come from. A place is a path in what the agent had read by then. Taking one of many is a choice, and why it was made is not written anywhere: a list counts
/// only when it holds one thing, or when one thing alone in it is marked, like the usual supplier of a house.
/// </summary>
internal static class AgentWayPlaces
{
    public const string From = "$from";
    public const string Is = "$is";

    // The only one of a list with this answer: «?preferred».
    private const char Marked = '?';

    // The day of a moment: «2026-12-25» out of «2026-12-25T10:00:00Z».
    private const string DayOf = "#day";
    private const int DayLength = 10;

    /// <summary>What the agent could read before its action number <paramref name="turn"/>.</summary>
    public static JsonElement ReadBefore(AgentWorkCase work, int turn)
    {
        var read = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["given"] = work.Given };
        for (var i = 0; i < turn; i++)
            read[i.ToString(CultureInfo.InvariantCulture)] = work.Turns[i].Result;
        return AgentJson.ToElement(read);
    }

    public static IEnumerable<(string Place, JsonElement Value)> All(JsonElement read, string place = "")
    {
        switch (read.ValueKind)
        {
            case JsonValueKind.Object:
                return read.EnumerateObject().Where(member => !member.Name.Contains('/', StringComparison.Ordinal) && !member.Name.StartsWith(Marked)).SelectMany(member => All(member.Value, $"{place}/{member.Name}"));
            case JsonValueKind.Array:
                return (read.GetArrayLength() == 1 ? All(read[0], $"{place}/0") : [])
                    .Concat(MarksIn(read).SelectMany(mark => All(OnlyOne(read, mark)!.Value, $"{place}/{Marked}{mark}")));
            case JsonValueKind.String when read.GetString() is { Length: > DayLength } text && AgentWayFacts.IsDay(text):
                return [(place, read), (place + DayOf, AgentJson.ToElement(text[..DayLength]))];
            case JsonValueKind.String or JsonValueKind.Number:
                return [(place, read)];
            default:
                return [];
        }
    }

    public static IEnumerable<string> AmongMany(JsonElement read, bool isOneOfMany = false) => read.ValueKind switch
    {
        JsonValueKind.Object => read.EnumerateObject().SelectMany(member => AmongMany(member.Value, isOneOfMany)),
        JsonValueKind.Array => read.EnumerateArray().SelectMany(item => AmongMany(item, isOneOfMany || read.GetArrayLength() > 1)),
        JsonValueKind.String when isOneOfMany => [read.GetString()!],
        _ => [],
    };

    /// <returns><c>null</c> when a place is empty or two of them do not agree.</returns>
    public static JsonElement? Fill(JsonElement template, JsonElement read)
    {
        switch (template.ValueKind)
        {
            case JsonValueKind.Object when template.TryGetProperty(From, out var places):
                JsonElement? value = template.TryGetProperty(Is, out var known) ? known : null;
                foreach (var place in places.EnumerateArray())
                {
                    if (At(read, place.GetString()!) is not { } found || (value is { } before && !JsonElement.DeepEquals(before, found)))
                        return null;
                    value = found;
                }

                return value;
            case JsonValueKind.Object:
                var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var member in template.EnumerateObject())
                {
                    if (Fill(member.Value, read) is not { } filled)
                        return null;
                    members[member.Name] = filled;
                }

                return AgentJson.ToElement(members);
            case JsonValueKind.Array:
                var items = template.EnumerateArray().Select(item => Fill(item, read)).ToList();
                return items.Contains(null) ? null : AgentJson.ToElement(items);
            default:
                return template;
        }
    }

    private static JsonElement? At(JsonElement read, string place)
    {
        var isDay = place.EndsWith(DayOf, StringComparison.Ordinal);
        var here = read;
        foreach (var name in (isDay ? place[..^DayOf.Length] : place).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (here.ValueKind == JsonValueKind.Array)
            {
                if ((name.StartsWith(Marked) ? OnlyOne(here, name[1..]) : here.GetArrayLength() == 1 ? here[0] : null) is not { } one)
                    return null;
                here = one;
            }
            else if (here.ValueKind != JsonValueKind.Object || !here.TryGetProperty(name, out here))
                return null;
        }

        if (!isDay)
            return here.ValueKind is JsonValueKind.String or JsonValueKind.Number ? here : null;
        return here.ValueKind == JsonValueKind.String && here.GetString() is { Length: > DayLength } text && AgentWayFacts.IsDay(text) ? AgentJson.ToElement(text[..DayLength]) : null;
    }

    private static IEnumerable<string> MarksIn(JsonElement list) => list.EnumerateArray()
        .Where(item => item.ValueKind == JsonValueKind.Object)
        .SelectMany(item => item.EnumerateObject().Where(member => member.Value.ValueKind == JsonValueKind.True).Select(member => member.Name))
        .Where(name => !name.Contains('/', StringComparison.Ordinal))
        .GroupBy(name => name, StringComparer.Ordinal).Where(same => same.Count() == 1).Select(same => same.Key).ToList();

    private static JsonElement? OnlyOne(JsonElement list, string mark)
    {
        var marked = list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(mark, out var value) && value.ValueKind == JsonValueKind.True).Take(2).ToList();
        return marked is [var only] ? only : null;
    }
}
