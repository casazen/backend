using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Knowledge;
using Casazen.Infrastructure.Agents.Services.Knowledge;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// What a request is probably about, found by its words and without asking any AI. What is found is described to the model, the rest is only named: whatever it then names is described
/// too, so a word nobody thought of costs one more question to the model and never a function.
/// </summary>
internal sealed class BuilderShortlist
{
    public const int MostFunctions = 8;

    private const int MostSure = 4;
    private const int MostWithTheReadyFlow = 6;
    private const int MostPages = 4;
    private const int MostReady = 2;
    private const int MostYours = 5;
    private const int MostFlows = 6;
    private const int MostCards = 2;

    // A card about something else costs as much as a right one and leads astray: one idea in common with a way to say it is not enough, unless the request has only that one.
    private const int LeastInCommon = 2;

    private readonly BuilderAbilities _abilities;
    private readonly ProductSearch<string> _functions;
    private readonly ProductSearch<AgentPage> _pages;
    private readonly ProductSearch<BuilderReadyFlow> _ready;
    private readonly ProductSearch<BuilderReadyFlow> _yours;
    private readonly ProductSearch<KnowledgeCard> _cards;
    private readonly Dictionary<string, IReadOnlyList<HashSet<string>>> _ideas;

    public BuilderShortlist(BuilderAbilities abilities)
    {
        _abilities = abilities;
        _functions = Search(abilities.Tools.Concat(abilities.Blocked.Select(blocked => blocked.Tool)), tool => tool.Name, tool => (
            $"{tool.Name} {abilities.Words.GetValueOrDefault(tool.Name)?.Title}", $"{tool.Description} {abilities.Words.GetValueOrDefault(tool.Name)?.Detail}"));
        _pages = Search(abilities.Pages, page => page, page => (page.Key, page.Meaning));
        _ready = SearchReady(abilities.Ready.Where(flow => flow.Origin != BuilderReadyOrigin.Experience));
        _yours = SearchReady(abilities.Ready.Where(flow => flow.Origin == BuilderReadyOrigin.Experience));
        _cards = Search(abilities.Cards, card => card, card => (string.Empty, string.Join(' ', card.Says)));
        _ideas = abilities.Cards.ToDictionary(card => card.Key, IReadOnlyList<HashSet<string>> (card) => [.. card.Says.Select(IdeasOf)], StringComparer.Ordinal);
    }

    /// <summary>
    /// The functions the words speak of, the ones CasaZen has and this person cannot use included. The best ones come first, then the ones of the ready flow that is about the same job,
    /// then one for each part of CasaZen the words name and nothing was found of: a request about three things is mostly about the first one, for a search.
    /// </summary>
    public IReadOnlyList<string> Functions(string words, int most = MostFunctions)
    {
        var plain = BuilderWords.Plain(words);
        var found = _functions.Find(plain, most);
        var sure = found.Take(MostSure).ToList();
        var near = sure.Concat(Ready(words).Take(1).SelectMany(flow => BuilderFlowText.FunctionsOf(flow.Definition)))
            .Concat(Cards(words).Take(1).SelectMany(card => card.Uses).Where(name => _abilities.Find(name) is not null)).Distinct(StringComparer.Ordinal).Take(MostWithTheReadyFlow).ToList();
        var areas = near.Select(AreaOf).ToHashSet(StringComparer.Ordinal);
        var others = plain.Split(' ').Except(BuilderWords.OfEverything, StringComparer.Ordinal).SelectMany(word => _functions.Find(word, 1)).Where(name => areas.Add(AreaOf(name))).ToList();
        return [.. near.Concat(others).Concat(found).Distinct(StringComparer.Ordinal).Take(most)];
    }

    public IReadOnlyList<AgentPage> Pages(string words) => _pages.Find(BuilderWords.Plain(words), MostPages);

    /// <summary>What the organization accepted for a request like this comes first, and takes the place of the same flow of CasaZen.</summary>
    public IReadOnlyList<BuilderReadyFlow> Ready(string words)
    {
        var plain = BuilderWords.Plain(words);
        var near = _yours.Find(plain, MostYours);
        IReadOnlyList<BuilderReadyFlow> yours = near.Count == 0 ? [] : [near.FirstOrDefault(flow => flow.Works && DoesTheSameJob(flow, near[0])) ?? near[0]];
        var taught = Cards(words).Select(RecipeOf).OfType<BuilderReadyFlow>();
        var found = _ready.Find(plain, MostReady + 1);

        // What they do not want gives its place to what comes after it, and is not hidden: they may still ask for it.
        var ready = found.Take(1).Concat(taught).Concat(found).DistinctBy(flow => flow.Key).OrderBy(flow => flow.IsLowered).Take(MostReady);
        return [.. yours, .. ready.Where(flow => !yours.Any(accepted => DoesTheSame(accepted, flow)))];
    }

    public IReadOnlyList<KnowledgeCard> Cards(string words)
    {
        var ideas = IdeasOf(words);
        var needed = Math.Min(LeastInCommon, ideas.Count);
        return needed == 0 ? [] : [.. _cards.Find(BuilderWords.Plain(words), _abilities.Cards.Count).Where(card => _ideas[card.Key].Any(said => ideas.Count(said.Contains) >= needed)).Take(MostCards)];
    }

    /// <summary><c>null</c> also when the card leads to a recipe this person cannot have.</summary>
    public BuilderReadyFlow? RecipeOf(KnowledgeCard card) => card.Recipe is null ? null : _abilities.Ready.FirstOrDefault(flow => flow.Key == card.Recipe);

    /// <summary>The flows of the organization worth describing. The others are named: with many of them the request would be longer than everything else.</summary>
    public IReadOnlyList<string> Flows(IReadOnlyDictionary<string, AgentFlowView> flows, string words, Guid? opened)
    {
        if (flows.Count <= MostFlows)
            return [.. flows.Keys];

        var near = Search(flows, flow => flow.Key, flow => (flow.Value.Flow.Name, $"{flow.Value.Definition.Goal?.Text} {WordsOf(flow.Value)}")).Find(BuilderWords.Plain(words), MostFlows);
        return [.. flows.Where(flow => flow.Value.Flow.Id == opened).Select(flow => flow.Key).Concat(near).Distinct(StringComparer.Ordinal)];
    }

    private static bool DoesTheSame(BuilderReadyFlow accepted, BuilderReadyFlow ready) =>
        accepted.Definition.Steps.Select(step => (step.Key, step.Kind)).SequenceEqual(ready.Definition.Steps.Select(step => (step.Key, step.Kind)))
        && accepted.Scripts.Select(script => script.Code).SequenceEqual(ready.Scripts.Select(script => script.Code))
        && accepted.Routines.Select(draft => draft.Routine.Event).SequenceEqual(ready.Routines.Select(draft => draft.Routine.Event));

    private static bool DoesTheSameJob(BuilderReadyFlow one, BuilderReadyFlow other) =>
        BuilderFlowText.FunctionsOf(one.Definition).ToHashSet(StringComparer.Ordinal).SetEquals(BuilderFlowText.FunctionsOf(other.Definition))
        && one.Routines.Select(draft => draft.Routine.Event).SequenceEqual(other.Routines.Select(draft => draft.Routine.Event));

    private static ProductSearch<BuilderReadyFlow> SearchReady(IEnumerable<BuilderReadyFlow> flows) => Search(flows, flow => flow, flow => (flow.Name, $"{flow.Description} {flow.Asked}"));

    private static HashSet<string> IdeasOf(string words) =>
        ProductWords.Of(BuilderWords.Plain(words)).Except(ProductWords.Of(string.Join(' ', BuilderWords.OfEverything)), StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);

    private static string AreaOf(string function) => function.Split('.')[0];

    private string WordsOf(AgentFlowView flow) =>
        string.Join(' ', BuilderFlowText.FunctionsOf(flow.Definition).Select(name => _abilities.Words.GetValueOrDefault(name)?.Title ?? name));

    private static ProductSearch<TKey> Search<TItem, TKey>(IEnumerable<TItem> items, Func<TItem, TKey> key, Func<TItem, (string Title, string Text)> words) =>
        new(items.Select(item => (key(item), words(item))).Select(item => (item.Item1, BuilderWords.Plain(item.Item2.Title), BuilderWords.Plain(item.Item2.Text))));
}
