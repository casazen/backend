using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>What came out of one composition, with the question still in the shape the conversation needs.</summary>
internal sealed record BuilderComposition(AgentFlowComposition Result, SaidQuestion? Question = null)
{
    public static BuilderComposition Of(AgentFlowCompositionOutcome outcome, int tokens, params string[] problems) => new(new AgentFlowComposition(outcome) { Tokens = tokens, Problems = problems });
}

/// <summary>Asks the model for a flow and accepts it only when the code has nothing to say. A flow that is not right goes back once, with the reasons.</summary>
public sealed class AgentFlowComposer(
    IAgentFlowService flows,
    BuilderCatalog catalog,
    BuilderDirectory directory,
    BuilderModel model,
    IEnumerable<IAgentScriptAnalyzer> analyzers,
    IOptions<AgentBuilderOptions> options,
    IOptions<GuestCheckInOptions> checkIn,
    TimeProvider clock,
    ILogger<AgentFlowComposer> logger) : IAgentFlowComposer
{
    private const int Attempts = 2;
    private const int MaxListedFlows = 60;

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
        return new BuilderContext(orgId, userId, abilities, places, listed, state, clock.GetUtcNow().UtcDateTime, purpose);
    }

    internal async Task<BuilderComposition> ComposeAsync(BuilderContext context, Understanding said, AgentRequestProposal? previous, CancellationToken ct)
    {
        var place = context.State.Place;
        var candidates = new Dictionary<string, AgentFlowView>(StringComparer.Ordinal);
        foreach (var reference in BuilderFlowFinder.Among(context, said))
            candidates[reference] = await flows.GetAsync(context.OrgId, context.UserId, context.Refs.Flow(reference)!.Flow.Id, ct);

        var mayAsk = context.MayAsk(options.Value.MaxQuestions);
        var system = BuilderPrompts.Compose(context, mayAsk, place.Separate);
        var messages = new List<AgentModelMessage> { new(AgentModelRole.User, RequestOf(context, said, candidates, previous)) };
        var tokens = 0;
        for (var attempt = 1; ; attempt++)
        {
            var answer = await model.AskAsync<PlanAnswer>(context.OrgId, system, messages, BuilderSchemas.Plan, context.Purpose, ct);
            tokens += answer.Tokens;
            if (answer.Failure is BuilderFailure.OutOfCredit or BuilderFailure.Unavailable)
                return BuilderComposition.Of(answer.Failure == BuilderFailure.OutOfCredit ? AgentFlowCompositionOutcome.OutOfCredit : AgentFlowCompositionOutcome.Unavailable, tokens);

            IReadOnlyList<string> problems = ["the answer is not the object that was asked"];
            if (answer.Value is { } plan)
            {
                var read = Accept(plan, context, candidates, previous, mayAsk);
                if (read.Composition is { } composition)
                    return composition with { Result = composition.Result with { Tokens = tokens } };

                problems = read.Problems;
                messages.Add(new AgentModelMessage(AgentModelRole.Assistant, AgentJson.Serialize(plan)));
            }

            logger.LogInformation("The Builder refused a flow of org {OrgId} at attempt {Attempt}: {Problems}", context.OrgId, attempt, string.Join("; ", problems));
            if (attempt == Attempts)
                return BuilderComposition.Of(AgentFlowCompositionOutcome.Invalid, tokens, [.. problems]);

            messages.Add(new AgentModelMessage(
                AgentModelRole.User,
                $"CasaZen cannot accept this:\n- {string.Join("\n- ", problems)}\nWrite the whole object again. If it cannot be put right with what there is here, use \"cannot\"."));
        }
    }

    private (BuilderComposition? Composition, IReadOnlyList<string> Problems) Accept(
        PlanAnswer plan, BuilderContext context, Dictionary<string, AgentFlowView> candidates, AgentRequestProposal? previous, bool mayAsk)
    {
        var place = context.State.Place;
        if (plan.Cannot is { } lack)
            return (new BuilderComposition(new AgentFlowComposition(AgentFlowCompositionOutcome.NotPossible) { Gap = BuilderGaps.From(lack, context) }), []);

        var relation = place.Separate ? PlanAnswer.NoRelation : plan.Relation;
        if (plan.Question is { } question && relation != PlanAnswer.Conflicts)
        {
            return mayAsk
                ? (new BuilderComposition(new AgentFlowComposition(AgentFlowCompositionOutcome.NeedsAnswer) { Question = context.Refs.InText(question.Text) }, question), [])
                : (null, ["question: you asked enough. Decide by yourself and say it in words"]);
        }

        AgentFlowView? other = null;
        if (relation != PlanAnswer.NoRelation && (plan.Flow is null || !candidates.TryGetValue(plan.Flow.Trim(), out other)))
            return (null, [$"flow: \"{plan.Flow}\" is not one of \"flows\""]);

        if (relation == PlanAnswer.Covers)
            return (new BuilderComposition(new AgentFlowComposition(AgentFlowCompositionOutcome.AlreadyDone) { Change = Already(context, plan, other!) }), []);

        var changed = relation == PlanAnswer.Changes ? other : null;
        var draft = BuilderPlanReader.Read(plan, context, changed, previous, analyzers.LastOrDefault(), (int)checkIn.Value.SessionLifetime.TotalDays);
        if (draft.Blocked is { } blocked)
            return (new BuilderComposition(new AgentFlowComposition(AgentFlowCompositionOutcome.NotPossible) { Gap = BuilderGaps.Of(blocked) }), []);
        if (draft.Proposal is not { } proposal)
            return (null, draft.Problems);

        if (changed is not null)
        {
            if (IsSame(changed, proposal))
                return (new BuilderComposition(new AgentFlowComposition(AgentFlowCompositionOutcome.AlreadyDone) { Change = Already(context, plan, changed) }), []);

            var after = BuilderPlanReader.Cut(context.Refs.InText(plan.After), 300) ?? proposal.Words;
            return (Written(proposal) with { Result = Written(proposal).Result with { Change = Already(context, plan, changed) with { After = after } } }, []);
        }

        // What the model did not see is looked at by the code: two flows on the same moment that write the same things do them twice.
        var conflict = relation == PlanAnswer.Conflicts ? other : place.Separate ? null : BuilderFlowFinder.InTheWayOf(context, proposal);
        return conflict is null
            ? (Written(proposal), [])
            : (new BuilderComposition(Written(proposal).Result with { Conflict = Already(context, plan, conflict) with { After = proposal.Words } }, plan.Question), []);
    }

    private static BuilderComposition Written(AgentRequestProposal proposal) => new(new AgentFlowComposition(AgentFlowCompositionOutcome.Written) { Proposal = proposal });

    private static AgentRequestMatch Already(BuilderContext context, PlanAnswer plan, AgentFlowView flow) =>
        new(flow.Flow.Id, flow.Flow.Name, BuilderPlanReader.Cut(context.Refs.InText(plan.Before), 300) ?? flow.Definition.Goal?.Text ?? flow.Flow.Name, string.Empty);

    private static bool IsSame(AgentFlowView flow, AgentRequestProposal proposal) =>
        proposal.Routines.Count == 0
        && proposal.Definition.ToJson() == flow.Definition.ToJson()
        && (proposal.Definition.Limits?.MaxAmount == flow.Flow.MaxAmount || proposal.Definition.Limits?.MaxAmount == flow.Definition.Limits?.MaxAmount)
        && (!proposal.ChangesHouses || (proposal.PropertyIds ?? []).Order().SequenceEqual((flow.Flow.PropertyIds ?? []).Order()))
        && proposal.Scripts.All(script => flow.Detail?.Scripts.Any(saved => saved.StepKey == script.StepKey && saved.Code == script.Code) == true);

    private static string RequestOf(BuilderContext context, Understanding said, Dictionary<string, AgentFlowView> candidates, AgentRequestProposal? previous) => AgentJson.Serialize(new
    {
        today = context.Today(),
        wish = context.WishOf(said),
        conversation = context.Conversation(),
        known = context.KnownNames(),
        files = context.Files(),
        place = context.Place(),
        flows = candidates.Select(flow => BuilderFlowText.Full(flow.Key, flow.Value, context.Places)),
        otherFlows = context.Flows.Where(flow => candidates.Values.All(candidate => candidate.Flow.Id != flow.Flow.Id)).Select(flow => flow.Flow.Name),
        draft = previous is null
            ? null
            : new
            {
                note = "The person is changing this draft, which is not on yet. A step with keep true stays as it is here.",
                previous.Name,
                goal = previous.Definition.Goal,
                starts = previous.Definition.Triggers,
                maxAmount = previous.Definition.Limits?.MaxAmount,
                steps = BuilderFlowText.Steps(previous.Definition, previous.Scripts.ToDictionary(script => script.StepKey, script => (script.Code, script.Explanation), StringComparer.Ordinal)),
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
