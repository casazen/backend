using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Search;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// The shield of one answer of the Builder. The people of the organization are known from the start; somebody CasaZen has never seen («Crea una prenotazione per …») is recognised
/// by how a name is written, because hiding a word too many costs nothing: it comes back in what the person reads.
/// </summary>
internal static partial class BuilderShield
{
    private const int MaxWordsOfNames = 6;

    public static AgentPromptShield For(BuilderPlaces places, AgentRequestState state, BuilderAbilities abilities)
    {
        var shield = new AgentPromptShield();
        shield.Know(places.Suppliers.Select(name => new AgentPromptPerson(AgentPersonKind.Supplier, name.Label)));
        shield.Know(places.Owners.Select(name => new AgentPromptPerson(AgentPersonKind.Owner, name.Label)));
        shield.Know(places.Colleagues.Select(name => new AgentPromptPerson(AgentPersonKind.Other, name.Label)));
        foreach (var name in state.Names.Where(name => name.Kind == AgentRequestNameKind.Guest))
            shield.Know([new AgentPromptPerson(AgentPersonKind.Guest, name.Label), new AgentPromptPerson(AgentPersonKind.Guest, name.Words)]);
        foreach (var name in state.Names.Where(name => name.Kind is not (AgentRequestNameKind.Guest or AgentRequestNameKind.House or AgentRequestNameKind.Booking) && name.Id is null))
            shield.Know([new AgentPromptPerson(AgentPersonKind.Other, name.Words)]);
        foreach (var name in state.Names.Where(name => name.Kind == AgentRequestNameKind.Booking))
            shield.Know([new AgentPromptPerson(AgentPersonKind.Guest, name.Label.Split('·')[0].Trim())]);

        var usual = UsualWords(places, abilities);
        // «Pulizie Splendor» for «Pulizie Splendor Roma»: learned again as somebody unknown, the AI would no longer read that it is a supplier.
        var known = places.Suppliers.Concat(places.Owners).Concat(places.Colleagues).Concat(state.Names.Where(name => name.Kind == AgentRequestNameKind.Guest))
            .Select(name => WordsOf(name.Label)).ToList();
        foreach (var message in state.Messages.Where(message => message.From == AgentRequestMessage.You))
        {
            shield.Know(FullNames(message.Text, usual)
                .Where(name => !known.Exists(WordsOf(name).IsSubsetOf))
                .Select(name => new AgentPromptPerson(AgentPersonKind.Other, name)));
        }

        // Numbered in the order of the conversation, which only grows: a person keeps the same placeholder from one question to the next, even days later.
        foreach (var message in state.Messages)
            shield.Protect(message.Text);
        return shield;
    }

    /// <summary>Two or more capitalised words in a row that are not the name of a house, of a town or of something CasaZen speaks of.</summary>
    internal static IReadOnlyList<string> FullNames(string text, IReadOnlySet<string> usual)
    {
        var words = Word().Matches(text);
        // Who writes a whole sentence with a capital in every word says nothing about names with them.
        if (words.Count > MaxWordsOfNames && words.All(word => char.IsUpper(word.Value[0])))
            return [];

        return
        [
            .. Capitalised().Matches(text)
                .Select(match => match.Value)
                .Where(name => !name.Split(' ').Where(part => char.IsUpper(part[0])).Any(part => usual.Contains(SearchText.Fold(part))))
                .Distinct(StringComparer.Ordinal),
        ];
    }

    private static HashSet<string> WordsOf(string name) => [.. Word().Matches(name).Select(word => SearchText.Fold(word.Value))];

    private static HashSet<string> UsualWords(BuilderPlaces places, BuilderAbilities abilities) =>
        places.PlaceWords
            .Concat(AgentPages.All.Select(page => page.Meaning))
            .Concat(abilities.Tools.Select(tool => tool.Description))
            .Concat(abilities.Blocked.Select(blocked => blocked.Tool.Description))
            .Concat(abilities.Skills.Select(skill => skill.Instructions))
            .Concat(abilities.Targets.Values.SelectMany(targets => targets).Select(target => target.Meaning))
            .Concat(abilities.Routines.Select(routine => routine.Name))
            .Concat(Enum.GetNames<Core.Entities.BookingSource>())
            .SelectMany(text => Word().Matches(text).Select(word => word.Value))
            .Where(word => char.IsUpper(word[0]))
            .Select(SearchText.Fold)
            .ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex(@"\p{L}[\p{L}\p{M}'’]*", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    // «L'ospite Anna Neri»: the article at the start of a sentence is not the first name of anybody.
    [GeneratedRegex(@"(?<![\p{L}\p{M}'’])(?!(?:L|Un|All|Nell|Sull|Quell|Quest|C|Com|Dov)['’]\p{Ll})\p{Lu}[\p{Ll}\p{M}'’][\p{L}\p{M}'’]*(?: (?:(?:de|di|da|del|della|dello|dei|degli|la|lo|le|van|von|der|dos|el|al|bin|ben) ){0,2}\p{Lu}[\p{Ll}\p{M}'’][\p{L}\p{M}'’]*){1,3}", RegexOptions.CultureInvariant)]
    private static partial Regex Capitalised();
}
