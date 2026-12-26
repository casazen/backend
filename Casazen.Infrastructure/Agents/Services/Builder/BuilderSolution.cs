using System.Globalization;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>How a flow does its job, in codes only: two drafts with the same one are the same solution, whatever they are called and whoever they are for.</summary>
internal sealed record BuilderSolution(string Kinds, string Functions, string Starts)
{
    private const char Between = '|';

    /// <summary>As it is kept and compared.</summary>
    public string Key => $"{Kinds}{Between}{Functions}{Between}{Starts}" is var key && key.Length > AgentBuilderSignal.SolutionMaxLength ? key[..AgentBuilderSignal.SolutionMaxLength] : key;

    public IReadOnlyList<string> FunctionList => Functions.Split(',', StringSplitOptions.RemoveEmptyEntries);

    public static BuilderSolution Of(AgentFlowDefinition definition, IReadOnlyList<AgentRoutineDraft> routines) => new(
        string.Join(',', definition.Steps.Select(step => step.Kind)),
        string.Join(',', BuilderFlowText.FunctionsOf(definition).Order(StringComparer.Ordinal)),
        string.Join(',', definition.Triggers.Select(trigger => trigger.Kind == AgentTriggerKind.Event ? trigger.Event ?? nameof(AgentTriggerKind.Event) : trigger.Kind.ToString())
            .Concat(routines.Select(draft => string.Create(
                CultureInfo.InvariantCulture, $"{draft.Routine.Event}:{draft.Routine.Days}:{draft.Routine.Hours}:{string.Join('+', draft.Routine.Actions.Select(action => action.Type))}")))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));

    public static BuilderSolution Of(BuilderReadyFlow flow) => Of(flow.Definition, flow.Routines);

    public static BuilderSolution FromKey(string key)
    {
        var parts = key.Split(Between);
        return new BuilderSolution(parts[0], parts.ElementAtOrDefault(1) ?? string.Empty, parts.ElementAtOrDefault(2) ?? string.Empty);
    }
}
