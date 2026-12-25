using System.Text.Json.Serialization;

namespace Casazen.Core.Agents.Models;

/// <summary>The stays of one house that arrive in one month, divided by context, with how many of them asked each thing. Numbers only: no text, no name, no booking.</summary>
public sealed record GuestRequestCounts(IReadOnlyList<GuestRequestCell> Cells)
{
    public static GuestRequestCounts FromStored(string json) => AgentJson.Read<GuestRequestCounts>(json) ?? new GuestRequestCounts([]);

    public string ToJson() => AgentJson.Serialize(this);
}

public sealed record GuestRequestCell(string Arrival, string Group, string? Language, string Season, int Stays, IReadOnlyDictionary<string, int> Asked)
{
    [JsonIgnore]
    public GuestStayContext Context => new(Arrival, Group, Language, Season);
}
