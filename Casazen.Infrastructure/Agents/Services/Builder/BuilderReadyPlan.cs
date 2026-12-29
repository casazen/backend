using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Search;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// The plan of a request that a ready flow satisfies as it is: there is nothing to write, so the model is not asked again. Whatever could be a difference, a number, a person, a file,
/// a draft, a flow that is already about the same job, leaves it to the model.
/// </summary>
internal static partial class BuilderReadyPlan
{
    public static PlanAnswer? Of(BuilderContext context, Understanding said, AgentRequestProposal? previous)
    {
        if (!said.Exact || SpeaksOfOne(context, said) || previous is not null || context.State.Files.Count > 0 || context.State.Place.FlowId is not null
            || context.Abilities.Ready.FirstOrDefault(flow => flow.Key == said.Ready?.Trim()) is not { IsLowered: false } ready)
        {
            return null;
        }

        var names = ready.Origin == BuilderReadyOrigin.Experience ? context.State.Names : SaidNames(context, said);
        if (!SpeaksOfTheSame(names, ready) || SaysANumberOfItsOwn(context, ready))
            return null;

        // What they accepted is already as they want it. The rest starts from how they corrected the last ones.
        if ((ready.Origin == BuilderReadyOrigin.Experience ? string.Empty : BuilderHints.HourFor(ready, context.Abilities.Learned)) is not { } hour)
            return null;

        // The words of a flow that name an hour would say the old one.
        if (hour.Length > 0 && BuilderPlanReader.Numbers(ready.Description).Count > 0)
            return null;

        // A routine of no flow on the same moment may already do it: the model compares the two.
        if (ready.Routines.Any(draft => context.Refs.Routines.Values.Any(there => there.IsActive && there.Event == AgentVocabulary.NameOf(draft.Routine.Event))))
            return null;

        if (!context.State.Place.Separate)
        {
            var own = context.Flows.FirstOrDefault(flow => flow.Flow.Id == ready.FlowId);
            IReadOnlyList<AgentFlowView> there =
            [
                .. BuilderFlowFinder.OfTheSameJob(context, ready.Definition).Concat(own is null ? [] : [own]).DistinctBy(flow => flow.Flow.Id)
                    .Where(flow => !context.Abilities.HasSkill || !WorksElsewhere(flow, names)),
            ];
            if (there.Count > 0)
            {
                return hour.Length == 0 && there.FirstOrDefault(flow => IsAlready(flow, ready, names)) is { } same
                    ? new PlanAnswer { Relation = PlanAnswer.Covers, Flow = context.Refs.OfFlow(same.Flow.Id) }
                    : null;
            }
        }

        return new PlanAnswer
        {
            Relation = PlanAnswer.NoRelation,
            Ready = ready.Key,
            Name = ready.Name,
            Words = ready.Description,
            Starts = hour.Length == 0 || !ready.Definition.Triggers.Any(HasAnHour) || SaysANumber(context) ? null : [.. ready.Definition.Triggers.Select(trigger => HasAnHour(trigger) ? trigger with { Time = hour } : trigger)],
            Houses = names.All(name => name.Kind != AgentRequestNameKind.House) ? null : [.. names.Where(name => name.Kind == AgentRequestNameKind.House).Select(context.Refs.Of)],
            Steps = [.. ready.Definition.Steps.Select(step => new PlanStep { Key = step.Key, Keep = true })],
        };
    }

    // A flow the person speaks of is theirs to change, and no ready one takes its place. One the model only thought of is compared further down, by what it does.
    private static bool SpeaksOfOne(BuilderContext context, Understanding said) =>
        said.Flows.Count > 0 && (said.Intent != Understanding.Automation || AFlow().IsMatch(context.Said)
            || said.Flows.Any(reference => context.Refs.Flow(reference) is { } flow && SearchText.Fold(context.Said).Contains(SearchText.Fold(flow.Flow.Name), StringComparison.Ordinal)));

    /// <summary>The flow that is there is the ready one, on the houses the person speaks of.</summary>
    public static bool IsAlready(AgentFlowView flow, BuilderReadyFlow ready, IReadOnlyList<AgentRequestName> names)
    {
        if (flow.Flow.Status != AgentFlowStatus.Active || !Covers(flow, names))
            return false;

        // Experience only offers the active version it learned. For other flows the step keys alone
        // tell us neither when they run nor what code runs behind a script or routine.
        if (ready.FlowId == flow.Flow.Id)
            return true;
        return ready.Scripts.Count == 0 && ready.Routines.Count == 0
            && flow.Definition.WithWaysOf(null).ToJson() == ready.Definition.WithWaysOf(null).ToJson();
    }

    // A person only the code recognised was no difference for who understood the request and found it exact.
    private static IReadOnlyList<AgentRequestName> SaidNames(BuilderContext context, Understanding said)
    {
        var written = BuilderDirectory.WrittenIn(context.Said, context.Places);
        return
        [
            .. context.State.Names.Where(name => !written.Any(other => other.Kind == name.Kind && other.Id == name.Id)
                || said.Names.Any(item => item.Kind.Equals(name.Kind.ToString(), StringComparison.OrdinalIgnoreCase))),
        ];
    }

    // A flow about one house or one supplier is right only for who speaks of them again.
    private static bool SpeaksOfTheSame(IReadOnlyList<AgentRequestName> names, BuilderReadyFlow ready)
    {
        var written = ready.Origin == BuilderReadyOrigin.Experience ? BuilderExperience.IdsIn(ready) : [];
        return names.All(name => name.Id is { } id && (name.Kind == AgentRequestNameKind.House || written.Contains(id, StringComparer.OrdinalIgnoreCase)))
            && written.All(id => names.Any(name => id.Equals(name.Id, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool HasAnHour(AgentFlowTrigger trigger) => !string.IsNullOrEmpty(trigger.Time);

    private static bool SaysANumber(BuilderContext context)
    {
        var houses = NumbersOfTheNames(context);
        return BuilderPlanReader.Numbers(context.Said).Any(number => !houses.Contains(number));
    }

    private static IReadOnlySet<decimal> NumbersOfTheNames(BuilderContext context) => BuilderPlanReader.Numbers(string.Join(' ', context.State.Names.Select(name => $"{name.Words} {name.Label}")));

    private static bool SaysANumberOfItsOwn(BuilderContext context, BuilderReadyFlow ready)
    {
        var known = BuilderPlanReader.Numbers($"{ready.Definition.ToJson()} {ready.Description} {string.Join(' ', ready.Scripts.Select(script => $"{script.Code} {script.Explanation}"))} {AgentJson.Serialize(ready.Routines)} {(ready.Origin == BuilderReadyOrigin.Experience ? ready.Asked : string.Empty)}");
        var houses = NumbersOfTheNames(context);
        return BuilderPlanReader.Numbers(context.Said).Any(number => !known.Contains(number) && !houses.Contains(number));
    }

    private static bool WorksElsewhere(AgentFlowView flow, IReadOnlyList<AgentRequestName> names) =>
        flow.Flow.PropertyIds is { } works && names.Any(name => name.Kind == AgentRequestNameKind.House)
        && !names.Any(name => works.Any(id => id.ToString("D").Equals(name.Id, StringComparison.OrdinalIgnoreCase)));

    [GeneratedRegex(@"\b(?:fluss[oi]|automatism[oi]|automazion[ei]|routine|workflows?|flows?|automations?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AFlow();

    public static bool Covers(AgentFlowView flow, IReadOnlyList<AgentRequestName> houses) =>
        flow.Flow.PropertyIds is not { } works || (houses.Any(name => name.Kind == AgentRequestNameKind.House) && houses.Where(name => name.Kind == AgentRequestNameKind.House).All(house => works.Any(id => id.ToString("D").Equals(house.Id, StringComparison.OrdinalIgnoreCase))));
}
