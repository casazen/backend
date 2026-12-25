using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents;

public enum AgentPlanKind
{
    Run,
    Skip,
    Finished,
}

public sealed record AgentPlan(AgentPlanKind Kind, AgentFlowStep? Step = null);

/// <summary>Which step comes next, with no AI: the order, the conditions and the steps sent back are in the definition and in the state of the run.</summary>
public static class AgentFlowPlanner
{
    // True when the steps are over: the goal of a flow whose result is its own steps.
    public const string StepsCompletedCheck = "steps.completed";

    /// <summary>The conditions on the state of the case to look at before <see cref="Next"/>; the ones on another step are in the state already.</summary>
    public static IReadOnlyList<string> Conditions(AgentFlowDefinition definition, AgentRunState state)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(state);

        return definition.Steps
            .Where(step => step.When is not null && StateOf(state, step.Key) == AgentStepState.Pending && IsReady(state, step))
            .Select(step => AgentFlowCondition.Parse(step.When!))
            .Where(condition => condition.StepKey is null)
            .Select(condition => condition.Code)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    public static AgentPlan Next(AgentFlowDefinition definition, AgentRunState state, IReadOnlyDictionary<string, bool> conditions)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(conditions);

        if (definition.Steps.FirstOrDefault(step => StateOf(state, step.Key) == AgentStepState.Active) is { } active)
            return new AgentPlan(AgentPlanKind.Run, active);

        AgentFlowStep? deferred = null;
        foreach (var step in definition.Steps)
        {
            if (StateOf(state, step.Key) != AgentStepState.Pending || !IsReady(state, step))
                continue;

            if (step.When is null)
                return new AgentPlan(AgentPlanKind.Run, step);

            var condition = AgentFlowCondition.Parse(step.When);
            if (condition.StepKey is { } key)
            {
                // How another step ended does not change any more, unless that step is sent back, which reopens this one too.
                if (!IsOver(StateOf(state, key)))
                {
                    deferred ??= step;
                    continue;
                }

                var met = (state.Steps[key].Outcome == condition.StepOutcome) != condition.Negated;
                return new AgentPlan(met ? AgentPlanKind.Run : AgentPlanKind.Skip, step);
            }

            if (conditions.TryGetValue(condition.Code, out var value) && value != condition.Negated)
                return new AgentPlan(AgentPlanKind.Run, step);
            if (deferred is null || !Blocks(definition, state, deferred))
                deferred = step;
        }

        // A step that waits for its condition holds the ones after it only while there is something else to do.
        return deferred is not null && Blocks(definition, state, deferred)
            ? new AgentPlan(AgentPlanKind.Skip, deferred)
            : new AgentPlan(AgentPlanKind.Finished);
    }

    /// <summary>Sends the work back to <paramref name="to"/>: it and everything that comes after it start again, with their memory.</summary>
    public static void SendBack(AgentFlowDefinition definition, AgentRunState state, string to, string reason)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(state);

        var reopened = new HashSet<string>(StringComparer.Ordinal) { to };
        bool grew;
        do
        {
            grew = false;
            foreach (var step in definition.Steps)
            {
                var condition = step.When is null ? null : AgentFlowCondition.Parse(step.When);
                if (step.After.Any(reopened.Contains) || (condition?.StepKey is { } key && reopened.Contains(key)))
                    grew |= reopened.Add(step.Key);
            }
        }
        while (grew);

        foreach (var key in reopened)
        {
            var step = state.Of(key);
            step.State = AgentStepState.Pending;
            step.Outcome = null;
            step.Output = null;
            step.Retries = 0;
            step.Action = 0;
            step.Visit++;
            step.Memory.Pending = null;
            step.Memory.StartedAt = null;
            step.Memory.Script = null;
            step.Memory.Reads.Clear();
            step.Memory.Writes.Clear();
        }

        state.Of(to).Memory.Note = reason;
    }

    private static bool Blocks(AgentFlowDefinition definition, AgentRunState state, AgentFlowStep step) =>
        definition.Steps.Any(other => other.After.Contains(step.Key) && StateOf(state, other.Key) == AgentStepState.Pending);

    private static bool IsReady(AgentRunState state, AgentFlowStep step) => step.After.All(key => IsOver(StateOf(state, key)));

    private static bool IsOver(AgentStepState state) => state is AgentStepState.Done or AgentStepState.Skipped or AgentStepState.Failed;

    private static AgentStepState StateOf(AgentRunState state, string key) =>
        state.Steps.TryGetValue(key, out var step) ? step.State : AgentStepState.Pending;
}
