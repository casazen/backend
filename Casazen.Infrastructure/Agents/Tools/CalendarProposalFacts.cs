using System.Globalization;
using Casazen.Core.Calendar.Contracts;

namespace Casazen.Infrastructure.Agents.Tools;

/// <summary>What the question about a change of the calendar says the same way whatever changes: the houses, the nights, and where the change arrives by itself.</summary>
internal static class CalendarProposalFacts
{
    public static Dictionary<string, string> Of(IEnumerable<string> houses, IReadOnlyCollection<DateOnly> changed, IEnumerable<CalendarChannel> channels)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["houses"] = string.Join(", ", houses),
            ["from"] = Day(changed.Min()),
            ["to"] = Day(changed.Max()),
            ["nights"] = changed.Count.ToString(CultureInfo.InvariantCulture),
        };
        var all = channels.ToList();
        if (Names(all.Where(channel => channel.Receives)) is { Length: > 0 } reached)
            facts["channels"] = reached;
        if (Names(all.Where(channel => !channel.Receives)) is { Length: > 0 } left)
            facts["byHand"] = left;
        return facts;
    }

    public static string Day(DateOnly day) => day.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    private static string Names(IEnumerable<CalendarChannel> channels) => string.Join(", ", channels.Select(channel => channel.Name).Distinct(StringComparer.OrdinalIgnoreCase));
}
