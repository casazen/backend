using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Services.Observability;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>What came out of one composition, with the question still in the shape the conversation needs.</summary>
internal sealed record BuilderComposition(AgentFlowComposition Result, SaidQuestion? Question = null)
{
    /// <summary><c>null</c> when the flow was not looked at: the Builder has no skill, or the flow is one that CasaZen already knows.</summary>
    public BuilderReview? Review { get; init; }

    public static BuilderComposition Of(AgentFlowCompositionOutcome outcome, int tokens, params string[] problems) => new(new AgentFlowComposition(outcome) { Tokens = tokens, Problems = problems });
}

/// <summary>
/// Asks the model for a flow and accepts it only when the code has nothing to say and its scripts run on the data of today. A flow that could be better goes back once, one that is
/// wrong twice, with the reasons and only what is needed to put it right.
/// A flow CasaZen already has as it is wanted is not asked at all.
/// </summary>
public sealed class AgentFlowComposer(
    IAgentFlowService flows,
    BuilderCatalog catalog,
    BuilderDirectory directory,
    BuilderExperience experience,
    BuilderModel model,
    IEnumerable<IAgentScriptAnalyzer> analyzers,
    IOptions<AgentBuilderOptions> options,
    IOptions<GuestCheckInOptions> checkIn,
    TimeProvider clock,
    ILogger<AgentFlowComposer> logger,
    IAgentTrialService? trials = null) : IAgentFlowComposer
{
    private const int MostCalls = 2;
    private const int MostCallsWhenWrong = 3;
    private const int MaxListedFlows = 60;

    // These are of the code itself. A function that is busy or refuses a case says nothing against the script.
    private static readonly HashSet<string> FaultsOfTheScript = new(StringComparer.Ordinal)
    {
        AgentScriptReasons.Error, AgentScriptReasons.Syntax, AgentScriptReasons.Recursion, AgentScriptReasons.OutputInvalid, AgentScriptReasons.CallInputInvalid,
        AgentScriptReasons.FunctionNotDeclared, AgentReasons.ToolInputInvalid,
    };

    public async Task<AgentFlowComposition> ComposeAsync(AgentFlowWish wish, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(wish);
        ArgumentException.ThrowIfNullOrWhiteSpace(wish.Instruction);

        var state = AgentRequestState.StartingFrom(wish.Instruction) with
        {
            Place = new AgentRequestPlace(wish.FlowId is null ? null : AgentRequestIntents.Edit, FlowId: wish.FlowId, Separate: wish.FlowId is null),

            // Nobody is there to answer: what is not clear is decided and said.
            Asked = options.Value.MaxQuestions,
        };
        var context = await ContextAsync(wish.OrgId, wish.UserId, state, wish.Purpose, ct);
        using var shield = AgentPromptShield.Enter(BuilderShield.For(context.Places, state, context.Abilities));
        return (await ComposeAsync(context, new Understanding { Intent = Understanding.Automation, Wish = wish.Instruction }, null, ct)).Result;
    }

    internal async Task<BuilderContext> ContextAsync(Guid orgId, string userId, AgentRequestState state, string purpose, CancellationToken ct)
    {
        var abilities = await catalog.LoadAsync(orgId, userId, ct);
        var places = await directory.LoadAsync(orgId, userId, abilities.Reach, ct);

        // What CasaZen does by itself is switched on and off, and cannot be written over by a request.
        var known = (await flows.ListAsync(orgId, userId, new AgentFlowFilter(), ct)).Where(flow => flow.Flow.BuiltinKey is null);

        // The opened flow, then the ones that are on: with very many flows the ones nobody uses stay out.
        var listed = known.OrderByDescending(flow => flow.Flow.Id == state.Place.FlowId).ThenByDescending(flow => flow.Flow.Status == AgentFlowStatus.Active).Take(MaxListedFlows).ToList();
        abilities = await experience.WithAsync(orgId, abilities, places, listed, ct);
        return new BuilderContext(orgId, userId, abilities, places, listed, state, clock.GetUtcNow().UtcDateTime, purpose);
    }

    internal async Task<BuilderComposition> ComposeAsync(BuilderContext context, Understanding said, AgentRequestProposal? previous, CancellationToken ct)
    {
        var refused = new List<string>();
        var composition = await WriteAsync(context, said, previous, refused, ct);
        if (context.Abilities.HasSkill && previous is null)
            Used(context, said, composition.Result);
        if (composition is { Review: { } review, Result.Proposal: not null })
            Planned(context, review, refused);
        BuilderTrace.Current?.Refusals.UnionWith(refused);
        return composition with { Result = composition.Result with { Refused = [.. refused.Distinct(StringComparer.Ordinal)] } };
    }

    // The key of what was used and never the words: it says how often what the Builder knows is worth something, and which recipe nobody needs.
    private void Used(BuilderContext context, Understanding said, AgentFlowComposition result)
    {
        var known = context.Abilities.Ready.FirstOrDefault(flow => flow.Key == said.Ready?.Trim());
        var knowledge = known is null ? "none" : known.Origin == BuilderReadyOrigin.Experience ? "experience" : known.Key;
        var use = known is null ? "none" : result.Tokens == 0 ? "exact" : "started";
        logger.LogInformation(
            "The Builder used {Knowledge} ({Use}) with cards [{Cards}] for {Subject} of org {OrgId}: {Outcome}, {Tokens} tokens", knowledge, use,
            string.Join(", ", context.Near.Cards(context.Said).Select(card => card.Key)), context.Subject, context.OrgId, result.Outcome, result.Tokens);
        AgentMetrics.KnowledgeUsed(knowledge, use);
        BuilderTrace.Current?.Used(known is null ? null : knowledge, known is null ? null : use);
    }

    // Only codes and numbers: which rule was needed, and what the flow is expected to cost.
    private void Planned(BuilderContext context, BuilderReview review, List<string> refused)
    {
        var left = review.Doubts.Select(doubt => doubt.Code).Distinct(StringComparer.Ordinal).ToList();
        logger.LogInformation(
            "The Builder planned a flow of org {OrgId} for {Subject}: changed {Changed}, left {Left}, {PerCase} AI tokens a case ({Basis}), {PerMonth} a month in {Cases} cases",
            context.OrgId, context.Subject, string.Join(", ", review.Changed), string.Join(", ", left), review.Cost.PerCase, review.Cost.Basis, review.Cost.PerMonth, review.Cost.CasesPerMonth);
        foreach (var code in review.Changed)
            AgentMetrics.PlanLookedAt(code, "changed");
        foreach (var code in left)
            AgentMetrics.PlanLookedAt(code, "left");
        foreach (var code in refused.Where(code => IsDoubt(code) && !left.Contains(code)).Distinct(StringComparer.Ordinal))
            AgentMetrics.PlanLookedAt(code, "corrected");
        AgentMetrics.PlanEstimated(review.Cost.PerCase, review.Cost.Basis);
    }

    private static bool IsDoubt(string code) => BuilderArchitect.IsAboutPattern(code) || BuilderTrade.IsAboutTrade(code);

    // A lighter way is worth asking for only when a month of the flow saves more than the question costs. A mistake of the trade always is.
    private static IEnumerable<BuilderProblem> WorthAsking(BuilderReview review, int tokens) =>
        review.Doubts.Where(doubt => !BuilderArchitect.IsAboutPattern(doubt.Code) || review.Saving > tokens);

    private async Task<BuilderComposition> WriteAsync(BuilderContext context, Understanding said, AgentRequestProposal? previous, List<string> refused, CancellationToken ct)
    {
        context = context with { Wanted = said.Functions, WantsMore = said.Intent == Understanding.Automation };
        var mayAsk = context.MayAsk(options.Value);
        var candidates = new Dictionary<string, AgentFlowView>(StringComparer.Ordinal);
        if (BuilderReadyPlan.Of(context, said, previous) is { } known)
        {
            if (known.Flow is { } there)
                candidates[there] = context.Refs.Flow(there)!;
            if (Accept(known, context, candidates, previous, mayAsk).Composition is { } done)
                return done with { Review = null };
        }

        foreach (var reference in BuilderFlowFinder.Among(context, said))
            candidates[reference] = await flows.GetAsync(context.OrgId, context.UserId, context.Refs.Flow(reference)!.Flow.Id, ct);

        // A flow that only looks alike is compared, and not taken as the one to change: what it does is not needed one step after the other.
        var opened = context.State.Place.FlowId;
        var changing = candidates.Where(flow => said.Flows.Contains(flow.Key) || flow.Value.Flow.Id == opened).Select(flow => flow.Value).ToList();
        var focus = BuilderFocus.Of(context, said, changing, previous);
        var request = new AgentModelMessage(AgentModelRole.User, RequestOf(context, said, candidates, changing, previous));
        var answer = await model.AskAsync<PlanAnswer>(new BuilderCall(context, BuilderSchemas.Plan, BuilderPrompts.Compose(context, focus, mayAsk, candidates.Count > 0), [request]) { MaxCalls = MostCalls }, ct);
        var tokens = answer.Tokens;
        if (Failed(answer, tokens) is { } failed)
            return failed;

        var written = AtTheEnd(context, said, AsChange(said, answer.Value!, candidates));
        var plan = BuilderPlanRepair.Of(written, context.Abilities, BeforeOf(written, context, candidates, previous));
        var calls = answer.Calls;
        var mayCorrect = calls < MostCalls;
        var read = await TriedAsync(Accept(plan, context, candidates, previous, mayAsk), plan, context, mayCorrect, ct);

        // The model saw only the name of a function its script calls and guessed what to pass, or gave up on what can be prepared for a yes. The one time it can be corrected, it is told.
        var guessed = mayCorrect && read.Problems.Count == 0 ? Guessed(plan, said, focus, context.Abilities) : [];
        if (mayCorrect && read.Problems.Count == 0 && GaveUp(plan, said, context) is { } early)
            guessed.Add(early);

        if (mayCorrect && read.Composition?.Result is { Outcome: AgentFlowCompositionOutcome.Written, Proposal: { FlowId: null, Routines.Count: 0 } begun } && BuilderTrade.MissesTheEnd(context.Said, begun.Definition))
            guessed.Add(new BuilderProblem(BuilderProblem.NotTheEnd, "starts", "they speak of the moment the work is finished, and this starts before it is done: start from activityCompleted"));
        if (mayCorrect && read.Composition is { Result: { Proposal: { } drafted, Conflict: { } conflict } } && BuilderFlowFinder.DoneTwice(context, drafted.Definition, conflict.FlowId) is { Count: > 0 } twice)
        {
            var there = context.Refs.OfFlow(conflict.FlowId)!;
            candidates.TryAdd(there, context.Refs.Flow(there)!);
            guessed.Add(new BuilderProblem(
                BuilderProblem.AlreadyThere, "relation",
                $"the flow \"{conflict.Name}\" already does {string.Join(", ", twice)}. If this is all the person asked for, answer with relation \"covers\" and flow \"{there}\". Otherwise leave it out and write only the work they asked for that nobody does yet, with relation \"none\""));
        }

        if (mayCorrect && read.Composition?.Result is { Outcome: AgentFlowCompositionOutcome.Written, Proposal: { } silent } && TellsNobody(silent, context.Abilities))
        {
            guessed.Add(new BuilderProblem(
                BuilderProblem.TellsNobody, "steps",
                "nobody would see what the flow finds. Let the last script return it as summary, a text in the language of the person, and put after it a confirm step with its key in input and when \"step.KEY.ok\""));
        }

        var isOnlyDoubt = guessed.Count == 0;
        if (mayCorrect && read.Composition?.Review is { } review)
            guessed.AddRange(WorthAsking(review, tokens));
        if (read.Composition is { } composition && guessed.Count == 0)
            return Shown(composition);

        IReadOnlyList<BuilderProblem> problems = guessed.Count > 0 ? guessed : read.Problems;
        Refused(context, plan, problems, calls);
        refused.AddRange(problems.Select(problem => problem.Code));
        BuilderComposition? kept = null;
        for (var most = guessed.Count > 0 ? MostCalls : MostCallsWhenWrong; calls < most;)
        {
            calls++;
            var corrected = await model.AskAsync<PlanAnswer>(CorrectionOf(context, focus.For(plan, problems, context), request, plan, problems, mayAsk, candidates.Count > 0, calls), ct);
            tokens += corrected.Tokens;
            if (corrected.Failure is BuilderFailure.OutOfCredit or BuilderFailure.Unavailable && guessed.Count == 0)
                return Failed(corrected, tokens)!;
            if (corrected.Value is not { } again)
                continue;

            var joined = AtTheEnd(context, said, StartedFrom(said, BuilderPlanRepair.Join(plan, again, problems), context.Abilities));
            var repaired = BuilderPlanRepair.Of(joined, context.Abilities, BeforeOf(joined, context, candidates, previous));
            var next = Accept(repaired, context, candidates, previous, mayAsk);
            if (next.Problems.Count > 0 && next.Problems.All(problem => problem.Code == BuilderProblem.WhyMissing))
                next = Accept(BuilderPlanRepair.WithoutReasons(repaired), context, candidates, previous, mayAsk);
            next = await TriedAsync(next, repaired, context, calls < most, ct);
            // It had written a flow, and gave up on it only because a part was wrong.
            if (calls < most && problems.All(problem => problem.Code != BuilderProblem.CardDoesIt) && GaveUp(repaired, said, context) is { } late)
                next = (null, [late]);
            if (next.Composition is { } right)
            {
                if (isOnlyDoubt && read.Composition is { } first && IsNoBetter(right, first))
                    break;
                if (kept is not null)
                {
                    if (!IsNoBetter(right, kept))
                        kept = right;
                    break;
                }

                // «Chiede le foto» when the job is closed and no photo can be added: the correction of something else was accepted with a mistake of the trade in it, and nobody
                // had been told. A call is left and it is worth it: what was written stays when the next one is no better.
                if (calls < most && MistakesOf(right) is { Count: > 0 } mistakes)
                {
                    kept = right;
                    (plan, problems) = (repaired, mistakes);
                    Refused(context, plan, problems, calls);
                    refused.AddRange(problems.Select(problem => problem.Code));
                    continue;
                }

                return Shown(right);
            }

            (plan, problems) = (repaired, next.Problems);
            Refused(context, plan, problems, calls);
            refused.AddRange(problems.Select(problem => problem.Code));
        }

        if (kept is not null)
            return Shown(kept);

        // Everything else in the first one was right, or it said why it cannot be done, and the trial still runs it before it is switched on.
        if (guessed.Count > 0)
            return Shown(read.Composition!);

        // The model could not write the difference it had in mind: the ready flow it had found is shown as it is, and the person says whether it is the one.
        if (DoesAllOf(context, said) && NearestReady() is { } whole)
            return whole with { Result = whole.Result with { Tokens = tokens } };

        if (previous is null && BuilderPlanRepair.AsAlert(plan, context.Said) is { } alert && Accept(alert, context, candidates, previous, mayAsk).Composition is { Result.Proposal: not null } told)
            return told with { Result = told.Result with { Tokens = tokens } };

        return BuilderComposition.Of(AgentFlowCompositionOutcome.Invalid, tokens, [.. problems.Select(problem => problem.ToString())]);

        BuilderComposition? NearestReady() =>
            BuilderReadyPlan.Of(context, said with { Exact = true }, previous) is { Flow: null } nearest && Accept(nearest, context, candidates, previous, mayAsk).Composition is { Result.Proposal: not null } ready
                ? ready with { Review = null }
                : null;

        // What was written still has a mistake of the trade, so it would not do what its words say. The ready flow that who understood the request found near it works: it is
        // shown as it is, and the person says whether it is the one.
        BuilderComposition Shown(BuilderComposition written)
        {
            var shown = MistakesOf(written).Count > 0 ? NearestReady() ?? written : written;
            return shown with { Result = shown.Result with { Tokens = tokens } };
        }
    }

    // They asked to change what is there and the model wrote only what changes, without saying of which flow.
    private static PlanAnswer AsChange(Understanding said, PlanAnswer plan, Dictionary<string, AgentFlowView> candidates) =>
        said.Intent == Understanding.Change && plan is { Steps: not { Count: > 0 }, Cannot: null, Question: null } && (plan.Relation ?? PlanAnswer.NoRelation) == PlanAnswer.NoRelation && candidates.Count > 0
            ? plan with { Relation = PlanAnswer.Changes, Flow = candidates.Keys.First(), Ready = null }
            : plan;

    // «Quando finiscono la pulizia»: who understood the request named the moment the work is finished, and who wrote the new flow started it before. Sent back, it would cost one more call.
    private static PlanAnswer AtTheEnd(BuilderContext context, Understanding said, PlanAnswer plan) =>
        plan is { Starts: [{ Kind: AgentTriggerKind.Event } only], Flow: null or "" } && (plan.Relation ?? PlanAnswer.NoRelation) == PlanAnswer.NoRelation
        && !string.Equals(only.Event, nameof(RoutineEventType.ActivityCompleted), StringComparison.OrdinalIgnoreCase)
        && (said.Starts.Any(start => start.Split(' ')[0].Equals(nameof(RoutineEventType.ActivityCompleted), StringComparison.OrdinalIgnoreCase))
            || (said.Starts.Count == 0 && context.Abilities.Ready.FirstOrDefault(flow => flow.Key == said.Ready?.Trim())?.Definition.Triggers.Any(IsTheEnd) == true))
        && BuilderTrade.SpeaksOfTheEnd(context.Said)
            ? plan with { Starts = [only with { Event = AgentVocabulary.NameOf(RoutineEventType.ActivityCompleted) }] }
            : plan;

    private static bool IsTheEnd(AgentFlowTrigger start) => string.Equals(start.Event, nameof(RoutineEventType.ActivityCompleted), StringComparison.OrdinalIgnoreCase);

    // A model that twice writes no steps has nothing to add to the ready flow it was understood to need.
    private static PlanAnswer StartedFrom(Understanding said, PlanAnswer plan, BuilderAbilities abilities) =>
        plan is { Steps: not { Count: > 0 }, Cannot: null, Question: null } && string.IsNullOrWhiteSpace(plan.Ready) && abilities.Ready.Any(flow => flow.Key == said.Ready?.Trim())
            ? plan with { Ready = said.Ready!.Trim() }
            : plan;

    /// <summary>
    /// Runs what the model wrote on the last cases of the organization, with no effect and without the AI: a script that stops there would stop every time, and the person would find out
    /// only after the yes. What a write gives back is not known in a trial, so a script that writes is sent back when there is a way to correct it, and never refused for it.
    /// </summary>
    private async Task<(BuilderComposition? Composition, IReadOnlyList<BuilderProblem> Problems)> TriedAsync(
        (BuilderComposition? Composition, IReadOnlyList<BuilderProblem> Problems) read, PlanAnswer plan, BuilderContext context, bool mayCorrect, CancellationToken ct)
    {
        if (trials is null || read.Composition is not { Result: { Outcome: AgentFlowCompositionOutcome.Written, Proposal: { Routines.Count: 0 } proposal } }
            || (proposal.FlowId is { } changed && context.Flows.All(flow => flow.Flow.Id != changed || !flow.CanEdit)))
        {
            return read;
        }

        var written = (plan.Steps ?? []).Where(step => step.Code is not null && step.Keep != true).Select(step => BuilderPlanReader.KeyOf(step.Key)).ToHashSet(StringComparer.Ordinal);
        if (!proposal.Scripts.Any(script => written.Contains(script.StepKey)))
            return read;

        var trial = await trials.TryDraftAsync(
            context.OrgId, context.UserId,
            new AgentTrialDraft(proposal.Name, proposal.Definition, proposal.Scripts, proposal.FlowId, proposal.PropertyIds, proposal.ChangesHouses) { OnlyCode = true }, ct);
        var problems = trial.Cases
            .Where(item => item.Outcome == AgentTrialOutcome.Fail && FaultsOfTheScript.Contains(item.ReasonCode) && item.StepKey is { } key && written.Contains(key))
            .DistinctBy(item => item.StepKey)
            .Where(item => mayCorrect || OnlyReads(proposal.Scripts.First(script => script.StepKey == item.StepKey), context.Abilities))
            .Select(item => new BuilderProblem(
                BuilderProblem.ScriptStops, $"{BuilderSteps.PathOf(plan.Steps!.ToList().FindIndex(step => BuilderPlanReader.KeyOf(step.Key) == item.StepKey))}.code",
                item.ReasonCode is AgentReasons.ToolInputInvalid or AgentScriptReasons.CallInputInvalid
                    ? "tried on the data of today, what it passes to a function is refused. Check the names and the formats of every input, and pass only values that are there"
                    : $"tried on the data of today it stops with {item.ReasonCode}{PlaceOf(plan, item)}. Read again what each function gives: use only those members, take the list out of the object, and mind an empty list, a missing member and a case without a booking"))
            .ToList();
        return problems.Count == 0 ? read : (null, problems);
    }

    // Only what the model wrote itself: the saved code has the identifiers in the place of the references.
    private static string PlaceOf(PlanAnswer plan, AgentTrialCase stopped) =>
        plan.Steps!.First(step => BuilderPlanReader.KeyOf(step.Key) == stopped.StepKey).Code is { } code && BuilderScriptPlace.Of(code, stopped.StoppedAt) is { } place
            ? $" at `{place}`"
            : string.Empty;

    private static bool OnlyReads(AgentScriptDraft script, BuilderAbilities abilities) => script.AllowedFunctions.All(name => abilities.Find(name) is { Effect: AgentToolEffect.Read });

    // What they asked for is done by what writes: a read that was named with it only looks before.
    private static List<string> DoingWhatWasAsked(BuilderContext context)
    {
        var known = context.Wanted.Select(context.Abilities.Find).OfType<AgentToolDescriptor>().ToList();
        var writing = known.Where(tool => tool.Effect != AgentToolEffect.Read).ToList();
        return [.. (writing.Count > 0 ? writing : known).Select(tool => tool.Name)];
    }

    // A doubt about the pattern is only about what a flow costs. The others say that it would not do what its words say.
    private static List<BuilderProblem> MistakesOf(BuilderComposition written) =>
        written.Review is { } review ? [.. review.Doubts.Where(doubt => !BuilderArchitect.IsAboutPattern(doubt.Code))] : [];

    // The first one was already good: a correction that gives up, asks, or costs more without putting a mistake right is not worth its place.
    private static bool IsNoBetter(BuilderComposition corrected, BuilderComposition first)
    {
        if (corrected.Result.Outcome != AgentFlowCompositionOutcome.Written || corrected.Review is not { } now || first.Review is not { } before)
            return true;

        var (mistakes, mistakesBefore) = (MistakesOf(corrected).Count, MistakesOf(first).Count);
        return mistakes > mistakesBefore || (mistakes == mistakesBefore && now.Cost.PerCase > before.Cost.PerCase);
    }

    private static BuilderCall CorrectionOf(
        BuilderContext context, BuilderFocus focus, AgentModelMessage request, PlanAnswer plan, IReadOnlyList<BuilderProblem> problems, bool mayAsk, bool hasFlows, int round) =>
        new(
            context, BuilderSchemas.Plan, BuilderPrompts.Compose(context, focus, mayAsk, hasFlows),
            [
                request,
                new AgentModelMessage(AgentModelRole.Assistant, BuilderFlowText.Compact(plan)),
                new AgentModelMessage(
                    AgentModelRole.User,
                    $"CasaZen cannot accept this:\n- {string.Join("\n- ", problems)}\nWrite only the members that change. When a step changes write steps with all of them, the ones that stay as you wrote them with only key and keep true. If it cannot be put right with what there is here, use \"cannot\"."),
            ])
        { Round = round, MaxCalls = 1 };

    private static BuilderComposition? Failed(BuilderAnswer<PlanAnswer> answer, int tokens) => answer.Failure switch
    {
        BuilderFailure.OutOfCredit => BuilderComposition.Of(AgentFlowCompositionOutcome.OutOfCredit, tokens),
        BuilderFailure.Unavailable => BuilderComposition.Of(AgentFlowCompositionOutcome.Unavailable, tokens),
        _ => answer.Value is null ? BuilderComposition.Of(AgentFlowCompositionOutcome.Invalid, tokens, "the answer is not the object that was asked") : null,
    };

    // What the flow is written over: BuilderPlanReader takes from there what the plan does not say.
    private static AgentFlowDefinition? BeforeOf(PlanAnswer plan, BuilderContext context, Dictionary<string, AgentFlowView> candidates, AgentRequestProposal? previous)
    {
        var changed = plan.Relation == PlanAnswer.Changes && !context.State.Place.Separate && plan.Flow is { } flow ? candidates.GetValueOrDefault(flow.Trim()) : null;
        return (previous is not null && previous.FlowId == changed?.Flow.Id ? previous.Definition : null) ?? changed?.Definition ?? context.Abilities.Ready.FirstOrDefault(ready => ready.Key == plan.Ready?.Trim())?.Definition;
    }

    private static bool TellsNobody(AgentRequestProposal proposal, BuilderAbilities abilities) =>
        proposal.Definition.Steps.All(step => step.Kind is AgentStepKind.Script or AgentStepKind.Check) && proposal.Scripts.Count > 0 && proposal.Scripts.All(script => OnlyReads(script, abilities));

    private static BuilderProblem? GaveUp(PlanAnswer plan, Understanding said, BuilderContext context) =>
        plan.Cannot is not null && context.Near.Cards(context.Said) is [var nearest, ..] cards
        && (cards.FirstOrDefault(card => card.Recipe is { } recipe && recipe == said.Ready?.Trim()) ?? nearest) is { Outcome: AgentRequestOutcomes.Proposal } card && card.Uses.All(name => context.Abilities.Find(name) is not null)
            ? new BuilderProblem(BuilderProblem.CardDoesIt, "cannot", $"this can be done: {card.Do} Write that flow, without cannot. Keep cannot only when they want something else")
            : null;

    private static List<BuilderProblem> Guessed(PlanAnswer plan, Understanding said, BuilderFocus focus, BuilderAbilities abilities) =>
    [
        .. plan.Cannot is not null && abilities.Ready.FirstOrDefault(flow => flow.Key == said.Ready?.Trim()) is { } ready
            ? [new BuilderProblem(BuilderProblem.ReadyDoesIt, "cannot", $"the ready flow {ready.Key} can be switched on today. When what is missing is only a detail, like a price that CasaZen decides, write the flow from it without cannot, and say in words what it does instead. Keep cannot when what is missing is what they really want")]
            : Array.Empty<BuilderProblem>(),
        .. CanBePrepared(plan, abilities) is { } prepared
            ? [new BuilderProblem(BuilderProblem.CanBePrepared, "cannot", $"{prepared} is there: it prepares the work and the person says the yes, which is all they can have. Write the flow with it, without cannot, and say in words that the yes is theirs. Use cannot again only if something else is missing")]
            : Array.Empty<BuilderProblem>(),
        .. (plan.Steps ?? []).SelectMany((step, index) => (step.Tools ?? []).Where(name => step.Code is { } code && !focus.Describes(name) && abilities.Find(name) is { } tool && !BuilderScriptCalls.PassesWhatIsTaken(code, tool))
            .Select(name => new BuilderProblem(BuilderProblem.NotDescribed, $"steps[{index.ToString(CultureInfo.InvariantCulture)}].code", $"you had only read the name of {name}: now it is described. Check what you pass to it"))),
    ];

    // «Pay by itself» is not there and «prepare the payment» is: the names a model gives to what is missing say which one it was looking at.
    private static string? CanBePrepared(PlanAnswer plan, BuilderAbilities abilities)
    {
        if (plan.Cannot?.Function?.Trim() is not { Length: > 0 } missing || missing.LastIndexOf('.') is not (> 0 and var end)
            || abilities.Find(missing) is not null || abilities.Blocked.Any(item => item.Tool.Name == missing))
        {
            return null;
        }

        var area = missing[..(end + 1)];
        var isNarrow = area.IndexOf('.', StringComparison.Ordinal) != end;
        return abilities.Tools.FirstOrDefault(tool => tool.Effect != AgentToolEffect.Read && tool.Name.StartsWith(area, StringComparison.Ordinal)
            && (isNarrow || tool.Effect == AgentToolEffect.SensitiveWrite || tool.Confirmation == AgentConfirmation.Always))?.Name;
    }

    private static List<AgentRequestName> HousesOf(BuilderContext context) => [.. context.State.Names.Where(name => name is { Kind: AgentRequestNameKind.House, Id: not null })];

    private static bool WorksOnlyOn(AgentFlowView flow, List<AgentRequestName> houses) =>
        flow.Flow.PropertyIds is { } works && works.Select(id => id.ToString("D")).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(houses.Select(house => house.Id!));

    private static bool DoesAllOf(BuilderContext context, Understanding said) =>
        context.Abilities.Ready.FirstOrDefault(flow => flow.Key == said.Ready?.Trim()) is { } ready
        && said.Functions.Select(name => BuilderPlanRepair.Known(name, context.Abilities.Vocabulary.Tools)).All(BuilderFlowText.FunctionsOf(ready.Definition).Contains);

    // The codes, and never the reasons: a reason can quote what the model or the person wrote.
    private void Refused(BuilderContext context, PlanAnswer plan, IReadOnlyList<BuilderProblem> problems, int round)
    {
        logger.LogInformation(
            "The Builder refused a flow of org {OrgId} for {Subject} at round {Round}: {Problems}",
            context.OrgId, context.Subject, round, string.Join(", ", problems.Select(problem => problem.Code).Distinct(StringComparer.Ordinal)));
        BuilderTrace.Current?.Wrote("compose", plan, problems.Select(problem => $"{problem.Code} {problem.Path}: {problem.Text}"));
    }

    private (BuilderComposition? Composition, IReadOnlyList<BuilderProblem> Problems) Accept(
        PlanAnswer plan, BuilderContext context, Dictionary<string, AgentFlowView> candidates, AgentRequestProposal? previous, bool mayAsk)
    {
        var place = context.State.Place;
        if (plan.Cannot is { } lack)
            return (new BuilderComposition(new AgentFlowComposition(AgentFlowCompositionOutcome.NotPossible) { Gap = BuilderGaps.From(lack, context) }), []);

        var relation = place.Separate ? PlanAnswer.NoRelation : plan.Relation ?? PlanAnswer.NoRelation;
        if (plan.Question is { } question && relation != PlanAnswer.Conflicts)
        {
            return mayAsk
                ? (new BuilderComposition(new AgentFlowComposition(AgentFlowCompositionOutcome.NeedsAnswer) { Question = context.Refs.InText(question.Text) }, question), [])
                : (null, [new BuilderProblem("question.too_many", "question", "you asked enough. Decide by yourself and say it in words")]);
        }

        AgentFlowView? other = null;
        if (relation != PlanAnswer.NoRelation && (plan.Flow is null || !candidates.TryGetValue(plan.Flow.Trim(), out other)))
            return (null, [new BuilderProblem("flow.unknown", "flow", $"\"{plan.Flow}\" is not one of \"flows\". When none of them is the one to change, relation is \"none\"")]);

        // «Fallo valere solo per Casa Navigli»: a flow that works on the others too is not already what they asked for.
        if (relation == PlanAnswer.Covers && context.WantsMore && other!.Flow.Status != AgentFlowStatus.Active)
            return (null, [new BuilderProblem("flow.inactive", "relation", "that flow is not active. Propose an active alternative, not an already covered job")]);

        if (relation == PlanAnswer.Covers && HousesOf(context) is { Count: > 0 } houses
            && !(context.WantsMore ? BuilderReadyPlan.Covers(other!, houses) : WorksOnlyOn(other!, houses)))
        {
            return (null,
            [
                new BuilderProblem(
                    BuilderProblem.OtherHouses, "relation",
                    $"\"{other!.Flow.Name}\" does not have the requested scope. If they want it only for these, answer with relation \"{PlanAnswer.Changes}\", flow \"{plan.Flow}\", houses [{string.Join(", ", houses.Select(house => $"\"{context.Refs.Of(house)}\""))}] and every step with keep"),
            ]);
        }

        if (relation == PlanAnswer.Covers)
            return (new BuilderComposition(new AgentFlowComposition(AgentFlowCompositionOutcome.AlreadyDone) { Change = Already(context, plan, other!) }), []);

        var changed = relation == PlanAnswer.Changes ? other : null;
        var draft = BuilderPlanReader.Read(plan, context, changed, previous, analyzers.LastOrDefault(), (int)checkIn.Value.SessionLifetime.TotalDays);
        if (draft.Blocked is { } blocked)
            return (new BuilderComposition(new AgentFlowComposition(AgentFlowCompositionOutcome.NotPossible) { Gap = BuilderGaps.Of(blocked) }), []);
        if (draft.Proposal is not { } proposal)
            return (null, draft.Problems);

        if (changed is not null && previous is null && context.WantsMore && place.FlowId != changed.Flow.Id && BuilderFlowFinder.IsAnotherJob(context, changed.Definition, proposal.Definition))
        {
            return (null,
            [
                new BuilderProblem(
                    "flow.other_moment", "relation",
                    $"\"{changed.Flow.Name}\" would do all of its work again at this other moment. Write a new flow with relation \"none\", its own starts, and only the steps they asked for now"),
            ]);
        }

        if (BuilderTrade.PaysAgainstTheWish(context.Said, proposal.Definition))
            return (null, [new BuilderProblem(BuilderTrade.PaymentNotWanted, "steps", "the person said without payments. Take the payment out: what is left has to do the rest of the request, like showing them the list")]);

        if (changed is null && previous is null && BuilderTrade.PaysWithoutBeingAsked(context.Said, context.Wanted, proposal.Definition))
            return (null, [new BuilderProblem(BuilderTrade.PaymentNotAsked, "steps", BuilderTrade.WhyNotToPay(DoingWhatWasAsked(context), proposal.Definition))]);

        if (changed is null && previous is null && BuilderTrade.MissesTheOffer(context.Said, proposal.Definition))
            return (null, [new BuilderProblem(BuilderTrade.PriceNotThere, "starts", $"they speak of the moment a supplier sends a price: start from supplierQuoteReceived, read the price there, accept it with {BuilderTrade.AcceptOffer} within what they said, and ask them for the rest. Nothing is requested and nothing is paid in this flow")]);

        BuilderReview? review = null;
        if (context.Abilities.HasSkill)
        {
            var ready = context.Abilities.Ready.FirstOrDefault(flow => flow.Key == plan.Ready?.Trim());
            review = BuilderArchitect.Review(proposal, BeforeOf(plan, context, candidates, previous), [.. previous?.Routines ?? [], .. ready?.Routines ?? []], context);
            proposal = review.Proposal;
        }

        if (changed is not null)
        {
            if (IsSame(changed, proposal))
                return (new BuilderComposition(new AgentFlowComposition(AgentFlowCompositionOutcome.AlreadyDone) { Change = Already(context, plan, changed) }), []);

            var after = BuilderPlanReader.Cut(context.Refs.InText(plan.After), 300) ?? proposal.Words;
            return (Written(proposal, review) with { Result = Written(proposal, review).Result with { Change = Already(context, plan, changed) with { After = after } } }, []);
        }

        // What the model did not see is looked at by the code: two flows on the same moment that write the same things do them twice.
        var conflict = relation == PlanAnswer.Conflicts ? other : place.Separate ? null : BuilderFlowFinder.InTheWayOf(context, proposal);
        if (conflict is not null && conflict.Flow.Status == AgentFlowStatus.Active && relation != PlanAnswer.Conflicts && plan.Ready is not null
            && IsSame(conflict, proposal) && BuilderReadyPlan.Covers(conflict, context.State.Names))
        {
            return (new BuilderComposition(new AgentFlowComposition(AgentFlowCompositionOutcome.AlreadyDone) { Change = Already(context, plan, conflict) }), []);
        }

        return conflict is null
            ? (Written(proposal, review), [])
            : (new BuilderComposition(Written(proposal, review).Result with { Conflict = Already(context, plan, conflict) with { After = proposal.Words } }, plan.Question) { Review = review }, []);
    }

    private static BuilderComposition Written(AgentRequestProposal proposal, BuilderReview? review) => new(new AgentFlowComposition(AgentFlowCompositionOutcome.Written) { Proposal = proposal }) { Review = review };

    private static AgentRequestMatch Already(BuilderContext context, PlanAnswer plan, AgentFlowView flow) =>
        new(flow.Flow.Id, flow.Flow.Name, BuilderPlanReader.Cut(context.Refs.InText(plan.Before), 300) ?? flow.Definition.Goal?.Text ?? flow.Flow.Name, string.Empty);

    private static bool IsSame(AgentFlowView flow, AgentRequestProposal proposal) =>
        proposal.Routines.Count == 0
        && proposal.Definition.ToJson() == flow.Definition.ToJson()
        && (proposal.Definition.Limits?.MaxAmount == flow.Flow.MaxAmount || proposal.Definition.Limits?.MaxAmount == flow.Definition.Limits?.MaxAmount)
        && (!proposal.ChangesHouses || (proposal.PropertyIds ?? []).Order().SequenceEqual((flow.Flow.PropertyIds ?? []).Order()))
        && proposal.Scripts.All(script => flow.Detail?.Scripts.Any(saved => saved.StepKey == script.StepKey && saved.Code == script.Code) == true);

    private static string RequestOf(BuilderContext context, Understanding said, Dictionary<string, AgentFlowView> candidates, List<AgentFlowView> changing, AgentRequestProposal? previous) => BuilderFlowText.Compact(new
    {
        today = context.Today(),
        wish = context.WishOf(said),
        conversation = context.Conversation(),
        known = context.KnownNames(),
        files = context.Files(),
        place = context.Place(),
        flows = candidates.Select(flow => BuilderFlowText.Full(flow.Key, flow.Value, context.Places, withCode: changing.Contains(flow.Value))),
        draft = previous is null
            ? null
            : new
            {
                note = "The person is changing this draft, which is not on yet. A step with keep true stays as it is here.",
                previous.Name,
                goal = previous.Definition.Goal,
                starts = previous.Definition.Triggers,
                maxAmount = previous.Definition.Limits?.MaxAmount,
                steps = BuilderFlowText.Steps(previous.Definition, previous.Scripts.ToDictionary(script => script.StepKey, script => ((string?)script.Code, script.Explanation), StringComparer.Ordinal)),
                routines = previous.Routines.Select(routine => new { routine.StepKey, routine.Routine.Name, routine.Routine.Summary, routine.Routine.Event, routine.Routine.Actions }),
            },
    });
}

/// <summary>What is said when something cannot be done: what is missing and what can be done in its place.</summary>
internal static partial class BuilderGaps
{
    public static AgentRequestGap From(SaidLack lack, BuilderContext context)
    {
        if (lack.Function is { Length: > 0 } name && context.Abilities.Blocked.FirstOrDefault(item => item.Tool.Name == name) is { } blocked)
            return Of(blocked) with { Alternative = Clean(lack.Nearest, context) };

        return new AgentRequestGap(
            BuilderPlanReader.Cut(context.Refs.InText(lack.Title), 80) ?? AgentBuilderTexts.Of("GapTitle"),
            BuilderPlanReader.Cut(context.Refs.InText(lack.Why), 300) ?? AgentBuilderTexts.Of("GapDetail"),
            Clean(lack.Nearest, context))
        {
            Missing = lack.Function is { } missing && FunctionName().IsMatch(missing) ? missing : null,
        };
    }

    // Said by the code and not by the model: why somebody cannot have something is not a matter of opinion.
    public static AgentRequestGap Of(BuilderBlocked blocked) => blocked.Why == BuilderBlock.Plan
        ? new AgentRequestGap(AgentBuilderTexts.Of("GapPlanTitle"), AgentBuilderTexts.Of("GapPlanDetail"), null)
        : new AgentRequestGap(AgentBuilderTexts.Of("GapPermissionTitle"), AgentBuilderTexts.Of("GapPermissionDetail"), null);

    private static string? Clean(string? nearest, BuilderContext context) => BuilderPlanReader.Cut(context.Refs.InText(nearest), 200);

    [GeneratedRegex(@"^[a-z]{2,30}(?:[._][a-z]{2,30}){1,4}$", RegexOptions.CultureInvariant)]
    private static partial Regex FunctionName();
}
