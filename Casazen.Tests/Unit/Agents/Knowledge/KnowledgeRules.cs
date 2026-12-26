using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Knowledge;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Services.Knowledge;
using Casazen.Infrastructure.Agents.Services.Scripts;
using Casazen.Tests.Unit.Agents.Builder;
using Microsoft.Extensions.Options;

namespace Casazen.Tests.Unit.Agents.Knowledge;

/// <summary>What the cards and the cases have to respect. Every problem says which line has it, so that who writes them can correct all of them at once.</summary>
internal static class KnowledgeRules
{
    /// <summary>The part of the words two texts have in common from which one is the other said again.</summary>
    private const double Same = 0.6;

    // Under this many words two different requests have the same ones by chance.
    private const int FewestWords = 3;

    private const int MostWordsOfCode = 45;

    private static readonly string[] Splits = [KnowledgeCase.Train, KnowledgeCase.Control, KnowledgeCase.Exam];

    private static readonly string[] Ends =
    [
        AgentRequestOutcomes.Proposal, AgentRequestOutcomes.Match, AgentRequestOutcomes.Conflict, AgentRequestOutcomes.Asking, AgentRequestOutcomes.Navigation, AgentRequestOutcomes.Action,
        AgentRequestOutcomes.NotPossible, AgentRequestOutcomes.Denied,
    ];

    private static readonly BuilderAbilities Abilities = BuilderWholeCatalog.Skilled;

    private static readonly AgentScriptAnalyzer Analyzer = new(Options.Create(new AgentScriptOptions()));

    private static readonly HashSet<string> Functions = [.. Abilities.Tools.Select(tool => tool.Name), .. Abilities.Targets.Values.SelectMany(targets => targets.Select(target => target.Target))];

    public static List<string> Problems(IReadOnlyList<KnowledgeCard> cards, IReadOnlyList<KnowledgeCase> cases)
    {
        var problems = new List<string>();
        problems.AddRange(cards.GroupBy(card => card.Key).Where(same => same.Count() > 1).Select(same => $"card {same.Key}: more than one has this key"));
        problems.AddRange(cases.GroupBy(known => known.Id).Where(same => same.Count() > 1).Select(same => $"case {same.Key}: more than one has this id"));
        problems.AddRange(cards.SelectMany(card => Of(card).Select(problem => $"card {card.Key}: {problem}")));
        problems.AddRange(cases.SelectMany(known => Of(known, cards).Select(problem => $"case {known.Id}: {problem}")));
        problems.AddRange(Mixed(cards, cases));
        return problems;
    }

    private static IEnumerable<string> Of(KnowledgeCard card)
    {
        if (card.Says.Count is < 4 or > 10)
            yield return $"{card.Says.Count} ways to say it, they have to be from 4 to 10";
        if (WordsOf(card.When) > 20 || WordsOf(card.Do) > MostWordsOfCode || WordsOf(card.Never) > 20 || WordsOf(card.Ask) > 20)
            yield return "one of its sentences is too long";
        if (AiTokenEstimator.Estimate(card.ForTheModel(withQuestion: true, card.Recipe)) is var tokens and >= KnowledgeCard.MostTokens)
            yield return $"{tokens} tokens, they have to be less than {KnowledgeCard.MostTokens}";
        if (!Ends.Contains(card.Outcome))
            yield return $"the outcome {card.Outcome} does not exist";
        foreach (var name in card.Uses.Where(name => !Functions.Contains(name)))
            yield return $"the function {name} does not exist";
        if (card.Recipe is { } recipe && !Abilities.Ready.Any(flow => flow.Key == recipe))
            yield return $"the recipe {recipe} does not exist";
        if (HasPersonalData([.. card.Says, card.When, card.Do, card.Never, card.Ask]))
            yield return "it has personal data";
    }

    private static IEnumerable<string> Of(KnowledgeCase known, IReadOnlyList<KnowledgeCard> cards)
    {
        if (known.Id.Length > 60 || known.Family.Split('.') is not { Length: 2 } parts || parts.Any(string.IsNullOrWhiteSpace))
            yield return "the id is too long or the family is not area.situation";
        if (!Splits.Contains(known.Split) || !KnowledgeKinds.All.Contains(known.Kind) || known.Lang is not ("it" or "en") || known.Confirm is not (null or "yes" or "no"))
            yield return "split, kind, lang or confirm has a value that does not exist";
        foreach (var end in known.Accepts.Prepend(known.Outcome).Where(end => !Ends.Contains(end)))
            yield return $"the outcome {end} does not exist";
        if (known.Skills.Count == 0 || known.Skills.Except(KnowledgeSkills.All).Any())
            yield return "it has no skill, or one that does not exist";
        if (known.Pilot && known.Split != KnowledgeCase.Train)
            yield return "only a case of train can be of the pilot";
        if (known.Unseen && (known.Split != KnowledgeCase.Exam || known.Card is not null))
            yield return "only a case of the exam without a card can be of a family never seen";
        if (known.Card is { } card && !cards.Any(there => there.Key == card))
            yield return $"the card {card} does not exist";
        foreach (var name in known.Uses.Concat(known.Avoids).Concat(known.Needs is { } needed ? [needed] : []).Concat(known.Then?.Expect ?? []).Concat(known.Then?.Never ?? []).Distinct().Where(name => !Functions.Contains(name)))
            yield return $"the function {name} does not exist";
        foreach (var start in new[] { known.Start, known.Plan?.Start, known.Then?.Happens }.OfType<string>().Distinct().Where(start => start != KnowledgeThen.Schedule && !Abilities.Vocabulary.Events.Contains(start)))
            yield return $"the event {start} does not exist";
        if (!KnowledgeBusinesses.All.Contains(known.Business) || known.Place?.On is { } page && !KnowledgePlace.Pages.Contains(page))
            yield return "the business or the page does not exist";
        if (known.Answers.Any(answer => !KnowledgeAnswer.Topics.Contains(answer.About) || string.IsNullOrWhiteSpace(answer.Says)))
            yield return "an answer is empty or about nothing that is asked";
        if (known.Then is { } then && (known.Outcome != AgentRequestOutcomes.Proposal || known.Confirm == "no" || (then.Person is { } person && !KnowledgeThen.People.Contains(person)) || (then.Ends is { } ends && !KnowledgeThen.Endings.Contains(ends))))
            yield return "what happens after can be said only for a proposal that is confirmed, with the values that exist";
        if (HasPersonalData([known.Text, known.Why, known.Doubt, .. known.Answers.Select(answer => answer.Says)]))
            yield return "it has personal data";
        if (known.Plan is { } plan)
        {
            if (known.Outcome != AgentRequestOutcomes.Proposal)
                yield return "only a proposal has a plan";
            foreach (var problem in Of(plan, known))
                yield return $"plan: {problem}";
        }
    }

    /// <summary>The plan somebody found right goes through the same reader as one of the model.</summary>
    private static IEnumerable<string> Of(KnowledgePlan plan, KnowledgeCase known)
    {
        if ((plan.Recipe ?? plan.Ready) is { } ready)
            return Abilities.Ready.Any(flow => flow.Key == ready) ? [] : [$"the ready flow {ready} does not exist"];
        if (plan.Steps.Count == 0)
            return ["it has no recipe, no ready flow and no steps"];

        var steps = new List<PlanStep>();
        foreach (var step in plan.Steps)
        {
            if (!Enum.TryParse<AgentStepKind>(step.Kind, ignoreCase: true, out var kind))
                return [$"the kind of step {step.Kind} does not exist"];
            // What a routine does is written in another shape, which has its own tests.
            if (kind == AgentStepKind.Routine)
                return step.Uses.Count == 0 && plan.Steps.Count == 1 ? [] : ["a routine is alone and has no functions"];
            steps.Add(StepOf(kind, step, steps));
        }

        var start = plan.Start ?? known.Start;
        var answer = new PlanAnswer
        {
            Name = "Prova",
            Goal = "Una prova",
            Starts = [start is null or KnowledgeThen.Schedule ? new AgentFlowTrigger { Kind = AgentTriggerKind.Schedule, Time = "18:00" } : new AgentFlowTrigger { Kind = AgentTriggerKind.Event, Event = start }],
            Steps = steps,
        };
        var draft = BuilderPlanReader.Read(answer, BuilderWholeCatalog.Context(AgentRequestState.StartingFrom(known.Text), Abilities), null, null, Analyzer, 7);
        return draft.Blocked is { } blocked ? [$"blocked by {blocked.Tool.Name}"] : draft.Problems.Select(problem => problem.ToString());
    }

    private static PlanStep StepOf(AgentStepKind kind, KnowledgeStep step, List<PlanStep> before)
    {
        var asked = before.LastOrDefault(there => there.Kind == "confirm")?.Key;
        var written = new PlanStep
        {
            Key = $"passo{before.Count + 1}",
            Kind = JsonNamingPolicy.CamelCase.ConvertName(kind.ToString()),
            Title = "Un passo",
            After = before.Count == 0 ? null : [before[^1].Key],
            When = asked is not null && asked == before[^1].Key ? $"step.{asked}.ok" : null,
        };
        return kind switch
        {
            AgentStepKind.Agent => written with { Tools = step.Uses, AgentName = "Aiuto", Why = "Ogni volta va capito un testo scritto da una persona.", Message = "Leggi e decidi." },
            AgentStepKind.Script => written with { Tools = step.Uses, Explanation = "Fa il lavoro.", Code = $"{string.Join(' ', step.Uses.Select(name => $"casazen.{name}({{}});"))} return {{}};" },
            AgentStepKind.Check => written with { Checks = step.Uses },
            AgentStepKind.Confirm => written with { Message = "Va bene?" },
            _ => written with { Target = step.Uses.Count > 0 ? step.Uses[0] : Abilities.Targets.TryGetValue(kind, out var targets) ? targets[0].Target : null, Spends = asked is not null },
        };
    }

    /// <summary>What is measured cannot be what was taught: neither the same family where it has to be new, nor the same words.</summary>
    private static IEnumerable<string> Mixed(IReadOnlyList<KnowledgeCard> cards, IReadOnlyList<KnowledgeCase> cases)
    {
        var train = cases.Where(known => known.Split == KnowledgeCase.Train).ToList();
        var seen = cases.Where(known => known.Split != KnowledgeCase.Exam).Select(known => known.Family).ToHashSet();
        foreach (var known in cases.Where(known => known.Unseen ? seen.Contains(known.Family) : known.Split == KnowledgeCase.Exam && !seen.Contains(known.Family)))
            yield return $"case {known.Id}: its family is{(known.Unseen ? string.Empty : " not")} among the ones of train and control";

        var taught = train.Select(known => (Where: $"case {known.Id}", Words: Words(known.Text))).Concat(cards.SelectMany(card => card.Says.Select(said => (Where: $"card {card.Key}", Words: Words(said))))).ToList();
        foreach (var known in cases.Where(known => known.Split != KnowledgeCase.Train))
        {
            var words = Words(known.Text);
            foreach (var (where, others) in taught.Where(one => AreTheSame(words, one.Words)))
                yield return $"case {known.Id}: it says the same as {where}";
        }
    }

    private static bool AreTheSame(HashSet<string> one, HashSet<string> other)
    {
        if (one.SetEquals(other) && one.Count > 0)
            return true;
        return one.Count >= FewestWords && other.Count >= FewestWords && (double)one.Intersect(other).Count() / one.Union(other).Count() >= Same;
    }

    private static HashSet<string> Words(string text) => [.. ProductWords.Of(text)];

    private static int WordsOf(string? text) => text?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length ?? 0;

    private static bool HasPersonalData(IEnumerable<string?> texts) => texts.OfType<string>().Any(text => AgentPromptPatterns.Scrub(text) != text);
}
