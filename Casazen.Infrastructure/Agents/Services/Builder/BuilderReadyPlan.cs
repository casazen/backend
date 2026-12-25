using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// The plan of a request that a ready flow satisfies as it is: there is nothing to write, so the model is not asked again. Whatever could be a difference, a number, a person, a file,
/// a draft, a flow that is already about the same job, leaves it to the model.
/// </summary>
internal static class BuilderReadyPlan
{
    public static PlanAnswer? Of(BuilderContext context, Understanding said, AgentRequestProposal? previous)
    {
        if (!said.Exact || said.Flows.Count > 0 || previous is not null || context.State.Files.Count > 0 || context.State.Place.FlowId is not null
            || context.Abilities.Ready.FirstOrDefault(flow => flow.Key == said.Ready?.Trim()) is not { } ready)
        {
            return null;
        }

        var names = context.State.Names;
        if (names.Any(name => name.Kind != AgentRequestNameKind.House || name.Id is null) || SaysANumberOfItsOwn(context, ready))
            return null;

        if (!context.State.Place.Separate && BuilderFlowFinder.OfTheSameJob(context, ready.Definition) is { Count: > 0 } there)
        {
            return there.FirstOrDefault(flow => HasTheSameSteps(flow.Definition, ready.Definition) && Covers(flow, names)) is { } same
                ? new PlanAnswer { Relation = PlanAnswer.Covers, Flow = context.Refs.OfFlow(same.Flow.Id) }
                : null;
        }

        return new PlanAnswer
        {
            Relation = PlanAnswer.NoRelation,
            Ready = ready.Key,
            Name = ready.Name,
            Words = ready.Description,
            Houses = names.Count == 0 ? null : [.. names.Select(context.Refs.Of)],
            Steps = [.. ready.Definition.Steps.Select(step => new PlanStep { Key = step.Key, Keep = true })],
        };
    }

    private static bool SaysANumberOfItsOwn(BuilderContext context, BuilderReadyFlow ready)
    {
        var known = BuilderPlanReader.Numbers($"{ready.Definition.ToJson()} {ready.Description} {string.Join(' ', ready.Scripts.Select(script => $"{script.Code} {script.Explanation}"))}");
        var houses = BuilderPlanReader.Numbers(string.Join(' ', context.State.Names.Select(name => $"{name.Words} {name.Label}")));
        return BuilderPlanReader.Numbers(context.Said).Any(number => !known.Contains(number) && !houses.Contains(number));
    }

    private static bool HasTheSameSteps(AgentFlowDefinition there, AgentFlowDefinition ready) => there.Steps.Select(step => (step.Key, step.Kind)).SequenceEqual(ready.Steps.Select(step => (step.Key, step.Kind)));

    private static bool Covers(AgentFlowView flow, IReadOnlyList<AgentRequestName> houses) =>
        flow.Flow.PropertyIds is not { } works || (houses.Count > 0 && houses.All(house => works.Any(id => id.ToString("D").Equals(house.Id, StringComparison.OrdinalIgnoreCase))));
}
