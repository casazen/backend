using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Improvement;

/// <summary>
/// The few things an improvement can say. Whoever writes it fills these fields and nothing else: limits, tools, confirmations, addresses and code have no place here, so they cannot
/// be asked for by mistake or by an instruction hidden in a text. A member that is <c>null</c> stays as it is.
/// </summary>
public sealed record AgentFlowPatch
{
    public IReadOnlyList<AgentStepPatch> Steps { get; init; } = [];

    public IReadOnlyList<AgentTriggerPatch> Triggers { get; init; } = [];

    /// <returns><c>null</c> when it speaks of a step or a start that is not there, or leaves everything as it was.</returns>
    public AgentFlowDefinition? Apply(AgentFlowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        if (Steps.Any(patch => definition.Find(patch.Key) is null) || Steps.Select(patch => patch.Key).Distinct(StringComparer.Ordinal).Count() != Steps.Count
            || Triggers.Any(patch => patch.Index < 0 || patch.Index >= definition.Triggers.Count) || Triggers.Select(patch => patch.Index).Distinct().Count() != Triggers.Count)
            return null;

        var steps = Steps.ToDictionary(patch => patch.Key, StringComparer.Ordinal);
        var triggers = Triggers.ToDictionary(patch => patch.Index);
        var changed = definition with
        {
            Steps = [.. definition.Steps.Select(step => steps.TryGetValue(step.Key, out var patch) ? patch.Apply(step) : step)],
            Triggers = [.. definition.Triggers.Select((trigger, index) => triggers.TryGetValue(index, out var patch) ? patch.Apply(trigger) : trigger)],
        };
        return string.Equals(changed.ToJson(), definition.ToJson(), StringComparison.Ordinal) ? null : changed;
    }
}

/// <param name="Message">What an agent is asked to do.</param>
/// <param name="After">The steps that come first.</param>
/// <param name="When">The condition to do it at all.</param>
public sealed record AgentStepPatch(string Key, string? Message = null, IReadOnlyList<string>? After = null, string? When = null)
{
    public AgentFlowStep Apply(AgentFlowStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        return step with { Message = Message?.Trim() ?? step.Message, After = After ?? step.After, When = When ?? step.When };
    }
}

public sealed record AgentTriggerPatch(int Index, string? Time = null, IReadOnlyList<int>? Days = null, int? OffsetHours = null)
{
    public AgentFlowTrigger Apply(AgentFlowTrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        return trigger with { Time = Time ?? trigger.Time, Days = Days ?? trigger.Days, OffsetHours = OffsetHours ?? trigger.OffsetHours };
    }
}
