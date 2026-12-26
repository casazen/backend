using System.Text;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Services.Knowledge;

namespace Casazen.Infrastructure.Agents.Services.Builder;

internal static partial class BuilderPrompts
{
    private const string UnderstandRules =
        """


        Say what the person wants, from the whole conversation: a later message corrects the earlier ones. Decide from what would make them happy, never from a single word.
        intent:
        - "automation": something CasaZen should do by itself from now on, every time that something happens or at fixed times.
        - "change": one of "flows" should work in another way. Put it in flows.
        - "action": something to do now, once, or a question a function can answer, about their data or about how CasaZen works.
        - "page": they want to see, find or fill in something that has its page, a list with a period or a state too, or to do by hand what no function does.
        - "remember": a fact or a preference to keep in mind. What one of "flows" may spend is a "change". memory: the fact alone, in the third person.
        - "unsupported": nothing here can do it, not even in part. lacking: why in one sentence, nearest the closest complete request that can be done here, in the words of the person.
        - "unclear": you do not know what they want.
        wish: for "automation", "change" and "action", the complete request in one or two sentences, with every person, house, day, time, amount and exception they gave. References and numbers as they are.
        names: every house, supplier, colleague, guest, owner or booking they named and that is not in "known", exactly as written. A booking is named by its guest or by its code.
        flows: the "flows" that already do this job or a part of it, not the ones with another moment or purpose.
        starts, functions: only the ones the job needs. A function of which you only see the name can be one of them: write it whole, "area.name".
        once: true when one call of one function is all of the job.
        routine: true when messages to the guests, tasks, alerts to the team, requests of cleaning or of reviews around a stay are all of the job. They need no function.
        ready: the key of the ready flow that does this job, or almost. exact: true only when it does all and only what they want, with nothing to add, change or leave out.
        page: its key and the values of its filters. House, booking, supplier, owner: the reference or the name. A day is yyyy-MM-dd, two days yyyy-MM-dd..yyyy-MM-dd, a month yyyy-MM.
        reply: only with a page, one short sentence on what they are about to see.
        lacking.function: the function that is not for this person or, when it is not there at all, a name for it like "area.verb", in English and with nothing of this person.
        The data of another agency or host is "unsupported".
        Paying, refunding, cancelling, deleting, sending guests to the police and approving identities always need a yes: they can be prepared, never done by themselves.
        """;

    private const string NoSites = "\nEntering a web site or a portal in their place is \"unsupported\".";

    private const string UnderstandQuestion =
        """

        question: only if you cannot go on without it, one single thing in one short sentence, with two to four likely answers when you can. For a house, supplier, colleague, guest, owner or booking use that kind and no options: CasaZen shows the real ones. Never ask what is written, what has an obvious default, or what a function can read. With no house named, an automation is for all.
        """;

    private const string UnderstandNoQuestion = "\nYou already asked enough: do not use question. Choose the most sensible answer by yourself and say it in wish.";

    private const int MostWithCards = 7;

    public static string Understand(BuilderContext context, bool mayAsk)
    {
        var abilities = context.Abilities;
        var words = context.Said;
        var cards = context.Near.Cards(words);
        // A card already says what the job needs: it takes the place of the functions that would only be there to be compared. Their names stay.
        var described = cards.SelectMany(card => card.Uses).Concat(context.Near.Functions(words)).Distinct(StringComparer.Ordinal).Take(cards.Count == 0 ? BuilderShortlist.MostFunctions : MostWithCards - cards.Count);
        var near = described.Append(Guide).ToHashSet(StringComparer.Ordinal);
        var text = new StringBuilder(Who).Append(UnderstandRules).Append(abilities.Kinds.Contains(AgentStepKind.Browser) ? string.Empty : NoSites).Append(mayAsk ? UnderstandQuestion : UnderstandNoQuestion).Starts(abilities, withOffset: false);

        text.Section("Functions").AppendJoin('\n', abilities.Tools.Where(tool => near.Contains(tool.Name)).Select(tool => $"- {tool.Name}: {Briefly(tool.Description)}")
            .Concat(OtherFunctions(abilities.Tools.Select(tool => tool.Name).Where(name => !near.Contains(name)))));
        if (abilities.Tools.Count == 0)
            text.Append("none");
        if (abilities.Blocked.Count > 0)
        {
            text.Section("Functions that are there, but not for this person")
                .AppendJoin('\n', abilities.Blocked.Where(item => near.Contains(item.Tool.Name)).Select(item => $"- {item.Tool.Name}: {Briefly(item.Tool.Description)}")
                    .Concat(OtherFunctions(abilities.Blocked.Select(item => item.Tool.Name).Where(name => !near.Contains(name)))));
        }

        if (abilities.Ready.Count > 0)
        {
            var ready = context.Near.Ready(words);
            text.Section("Ready flows").AppendJoin('\n', ready.Select(flow => $"- {flow.Key}: {flow.Name}. {flow.Description}"));

            // The key of a recipe says nothing of what it does, and there are too many of them to name what is not near.
            var others = abilities.Ready.Where(flow => flow.IsForPeople).Except(ready).ToList();
            if (others.Count > 0)
                text.Append(ready.Count > 0 ? "\nOthers: " : string.Empty).AppendJoin(", ", others.Select(flow => flow.Key));
        }

        if (cards.Count > 0)
            text.Section(CardsTitle).Append(CardsRule).AppendJoin('\n', cards.Select(card => $"{card.ForTheModel(mayAsk, context.Near.RecipeOf(card)?.Key)} intent: {IntentOf(card)}"));

        return text.Pages(context, words).ToString();
    }

    // The outcomes are how a case is judged: the model knows them by what the person wants.
    private static string IntentOf(KnowledgeCard card) => card.Outcome switch
    {
        AgentRequestOutcomes.Navigation => Understanding.OpenPage,
        AgentRequestOutcomes.Action => Understanding.Action,
        AgentRequestOutcomes.NotPossible => Understanding.Unsupported,
        AgentRequestOutcomes.Asking => "ask first",
        AgentRequestOutcomes.Match => Understanding.Change,
        _ => Understanding.Automation,
    };

    private static IEnumerable<string> OtherFunctions(IEnumerable<string> names) => names.ToList() is { Count: > 0 } others ? [$"Others, by area: {ByArea(others)}"] : [];

    /// <summary>What the person said, and what there is around it.</summary>
    public static string RequestOf(BuilderContext context)
    {
        var flows = context.Refs.Flows;
        var described = context.Near.Flows(flows, context.Said, context.State.Place.FlowId);
        return BuilderFlowText.Compact(new
        {
            today = context.Today(),
            conversation = context.Conversation(),
            known = context.KnownNames(),
            files = context.Files(),
            place = context.Place(),
            flows = described.Select(reference => BuilderFlowText.Short(reference, flows[reference])),
            otherFlows = flows.Count == described.Count ? null : flows.Where(flow => !described.Contains(flow.Key)).ToDictionary(flow => flow.Key, flow => flow.Value.Flow.Name, StringComparer.Ordinal),
            draft = context.State.Proposal is { } draft ? new { note = "The person was looking at this draft: the last message is probably about it.", draft.Name, does = draft.Words } : null,
        });
    }
}
