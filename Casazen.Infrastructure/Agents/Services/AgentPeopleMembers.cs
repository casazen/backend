using System.Text.Json;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// The members of a JSON value that hold a person, however the flow that wrote them calls them («ospite», «guests»). A person the organization does not know, like the husband of who
/// booked, has no other way to be told apart.
/// </summary>
internal static class AgentPeopleMembers
{
    private static readonly HashSet<string> People = new(StringComparer.Ordinal)
    {
        "ospite", "ospiti", "nomeospite", "nomiospiti", "nominativo", "nominativi", "nomecompleto", "nomecognome", "nomeecognome", "cliente", "clienti", "nomecliente", "intestatario",
        "capogruppo", "capofamiglia", "accompagnatore", "accompagnatori", "passeggero", "passeggeri", "viaggiatore", "viaggiatori", "persona", "persone",
        "guest", "guests", "guestnames", "firstname", "customer", "customers", "traveller", "travellers", "traveler", "travelers", "visitor", "visitors", "companion", "companions", "person", "people",
    };

    private static readonly HashSet<string> Surnames = new(StringComparer.Ordinal) { "cognome", "cognomi", "surname", "lastname" };

    private static readonly HashSet<string> Names = new(StringComparer.Ordinal) { "nome", "nomi", "name", "names", "first", "last" };

    public static IEnumerable<string> ValuesOf(JsonElement value, bool isPerson = false) => value.ValueKind switch
    {
        JsonValueKind.Object => InObject(value, isPerson),
        JsonValueKind.Array => value.EnumerateArray().SelectMany(item => ValuesOf(item, isPerson)),
        JsonValueKind.String when isPerson && IsName(value) => [value.GetString()!],
        _ => [],
    };

    /// <summary>«nome» alone may be the name of a towel: it is of a person next to a surname, or inside a guest.</summary>
    /// <param name="inPerson">The object is the value of a member that holds a person.</param>
    public static bool IsPerson(JsonElement parent, string member, bool inPerson)
    {
        var key = AgentPromptPatterns.Compact(member);
        return People.Contains(key) || Surnames.Contains(key)
               || (Names.Contains(key) && (inPerson || parent.EnumerateObject().Any(sibling => Surnames.Contains(AgentPromptPatterns.Compact(sibling.Name)))));
    }

    /// <summary>«4» under «persone» is how many they are.</summary>
    public static bool IsName(JsonElement value) => value.ValueKind == JsonValueKind.String && value.GetString()!.Any(char.IsLetter);

    private static IEnumerable<string> InObject(JsonElement value, bool isPerson)
    {
        var names = value.EnumerateObject().Where(member => member.Value.ValueKind == JsonValueKind.String && IsName(member.Value) && IsPerson(value, member.Name, isPerson))
            .Select(member => member.Value.GetString()!).ToList();

        // «nome» and «cognome» are one person: together they are also found written in full elsewhere.
        return names.Append(string.Join(' ', names)).Concat(value.EnumerateObject()
            .Where(member => member.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            .SelectMany(member => ValuesOf(member.Value, IsPerson(value, member.Name, isPerson))));
    }
}
