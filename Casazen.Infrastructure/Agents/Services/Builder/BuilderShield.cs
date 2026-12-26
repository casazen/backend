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
                .Concat(GivenNames(message.Text, usual))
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

    /// <summary>«scrivi a ginevra»: a first name alone, which nothing in how it is written tells from another word. The ones that are also a word, a day or a town are left out.</summary>
    internal static IReadOnlyList<string> GivenNames(string text, IReadOnlySet<string> usual) =>
        [.. Word().Matches(text).Select(match => match.Value).Where(word => SearchText.Fold(word) is var folded && CommonNames.Contains(folded) && !usual.Contains(folded)).Distinct(StringComparer.Ordinal)];

    private static readonly HashSet<string> CommonNames = new(
        ("""
        adriana adriano alberto aldo alessandra alessandro alessia alessio alfredo alice amelia andrea angela anna antonella antonio arianna arturo barbara beatrice bruno camilla carla carlo
        caterina cecilia chris claudia claudio cristina daniela daniele dario davide debora diego edoardo elena eleonora elisa elisabetta emanuele emma enrico enzo erica erika ettore
        eugenio fabio fabrizio federica federico filippo francesca francesco gabriele giacomo gianluca gianni ginevra giorgia giorgio giovanna giovanni giulia giulio giuseppe giuseppina
        greta guido ilaria irene isabella jacopo lara laura leonardo lorenza lorenzo luca lucia luciano ludovica luigi maddalena manuela marcello marco maria mario marta martina massimo
        matilde matteo mattia maurizio michela michele mirko monica nicola nicole noemi paola paolo pasquale patrizia piero pietro raffaele renato riccardo rita roberta roberto rosanna
        salvatore samuele sandro sara silvia silvio simona simone sofia stefania stefano teresa tommaso umberto valentina valeria valerio vincenzo
        amy anthony daniel david elizabeth emily hannah james jennifer jessica john julia kate katherine kevin laurent lisa lucas maximilian michael michelle natalie nicholas olivia oliver
        patrick peter philip rachel rebecca richard robert sarah sophie steven susan thomas william hans klaus jurgen pierre jean marie juan carlos miguel pablo
        """).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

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
