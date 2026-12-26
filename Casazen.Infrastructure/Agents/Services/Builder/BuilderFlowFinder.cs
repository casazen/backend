using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>Which of the flows that are there are worth comparing with a request, before the model looks at them one by one.</summary>
internal static class BuilderFlowFinder
{
    public const int MaxCandidates = 2;

    public static IReadOnlyList<string> Among(BuilderContext context, Understanding said)
    {
        if (context.State.Place.FlowId is { } opened && !context.State.Place.Separate && context.Refs.OfFlow(opened) is { } reference)
            return [reference];

        var starts = said.Starts.Select(start => start.Split(' ')[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var named = said.Flows.ToHashSet(StringComparer.Ordinal);
        return
        [
            .. context.Refs.Flows
                .Select(flow => (flow.Key, Score: Score(flow.Key, flow.Value, named, starts, said.Functions, context.Abilities)))
                .Where(flow => flow.Score > 0)
                .OrderByDescending(flow => flow.Score)
                .Take(MaxCandidates)
                .Select(flow => flow.Key),
        ];
    }

    /// <summary>The flows, on or off, that start at the same moment and change or send some of the same things.</summary>
    public static IReadOnlyList<AgentFlowView> OfTheSameJob(BuilderContext context, AgentFlowDefinition definition)
    {
        var writes = WritesOf(context.Abilities, definition);
        return writes.Count == 0
            ? []
            : [.. context.Flows.Where(other => other.Definition.Triggers.Any(theirs => definition.Triggers.Any(ours => SameMoment(ours, theirs))) && WritesOf(context.Abilities, other.Definition).Overlaps(writes))];
    }

    /// <summary>What a draft with some work of its own repeats of a flow that is there. Empty when all of it is the same work: then only the person can say who does it.</summary>
    public static IReadOnlyList<string> DoneTwice(BuilderContext context, AgentFlowDefinition draft, Guid flowId)
    {
        if (context.Flows.FirstOrDefault(flow => flow.Flow.Id == flowId) is not { } other)
            return [];

        var there = WritesOf(context.Abilities, other.Definition);
        var hasMore = WritesOf(context.Abilities, draft).Except(there, StringComparer.Ordinal).Any() || draft.Steps.Any(step => step.Kind is AgentStepKind.Builtin or AgentStepKind.Routine or AgentStepKind.Webhook);
        return hasMore ? [.. WritesOf(context.Abilities, draft).Intersect(there, StringComparer.Ordinal).Order(StringComparer.Ordinal)] : [];
    }

    /// <summary>New work at a moment the flow does not start from: put inside it, that moment would do again all the work that is there.</summary>
    public static bool IsAnotherJob(BuilderContext context, AgentFlowDefinition there, AgentFlowDefinition draft) =>
        draft.Triggers.Any(ours => ours.Kind == AgentTriggerKind.Event && !there.Triggers.Any(theirs => SameMoment(ours, theirs)))
        && WritesOf(context.Abilities, draft).Except(WritesOf(context.Abilities, there), StringComparer.Ordinal).Any();

    /// <summary>A flow that is on, starts at the same moment, on some of the same houses, and changes or sends the same things as the new one.</summary>
    public static AgentFlowView? InTheWayOf(BuilderContext context, AgentRequestProposal proposal) =>
        OfTheSameJob(context, proposal.Definition).FirstOrDefault(other => other.Flow.Status == AgentFlowStatus.Active
            && (other.Flow.PropertyIds is not { } houses || proposal.PropertyIds is not { } wanted || houses.Intersect(wanted).Any()));

    private static int Score(string reference, AgentFlowView view, HashSet<string> named, HashSet<string> starts, IReadOnlyList<string> functions, BuilderAbilities abilities)
    {
        var score = named.Contains(reference) ? 8 : 0;
        if (view.Definition.Triggers.Any(trigger => starts.Contains(trigger.Event ?? trigger.Kind.ToString())))
            score += 2;
        var used = BuilderFlowText.FunctionsOf(view.Definition);
        var writes = WritesOf(abilities, view.Definition);
        return score + functions.Distinct(StringComparer.Ordinal).Where(used.Contains).Sum(name => writes.Contains(name) ? 3 : 1);
    }

    private static HashSet<string> WritesOf(BuilderAbilities abilities, AgentFlowDefinition definition) =>
        BuilderFlowText.FunctionsOf(definition).Where(name => abilities.Find(name) is { Effect: not AgentToolEffect.Read }).ToHashSet(StringComparer.Ordinal);

    private static bool SameMoment(AgentFlowTrigger ours, AgentFlowTrigger theirs) => (ours.Kind, theirs.Kind) switch
    {
        (AgentTriggerKind.Event, AgentTriggerKind.Event) => ours.Event == theirs.Event,
        (AgentTriggerKind.Schedule, AgentTriggerKind.Schedule) => ours.Days.Count == 0 || theirs.Days.Count == 0 || ours.Days.Intersect(theirs.Days).Any(),
        _ => false,
    };
}
