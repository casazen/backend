using System.Globalization;
using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Models;

/// <summary>What a request can teach once its flow is on: the first draft, in numbers and codes only, what was refused and what it cost.</summary>
public sealed record AgentRequestLearning
{
    public AgentDraftShape? First { get; init; }

    public IReadOnlyList<string> Refused { get; init; } = [];

    public int Tokens { get; init; }

    public AgentRequestLearning After(AgentRequestProposal? draft, bool isFirst, IReadOnlyList<string> refused, int tokens) => new()
    {
        First = draft is not null && (isFirst || First is null) ? AgentDraftShape.Of(draft) : First,
        Refused = [.. (isFirst ? [] : Refused).Union(refused, StringComparer.Ordinal)],
        Tokens = (isFirst ? 0 : Tokens) + tokens,
    };
}

/// <summary>A draft without any of its words.</summary>
/// <param name="Starts">The moments it starts at, without the hour.</param>
/// <param name="Time">The hour of the first start that has one.</param>
public sealed record AgentDraftShape(int Agents, int Confirms, int Steps, string Starts, string? Time, int MessageLength)
{
    public static AgentDraftShape Of(AgentRequestProposal draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var definition = draft.Definition;
        var starts = definition.Triggers
            .Select(trigger => string.Create(CultureInfo.InvariantCulture, $"{trigger.Kind}:{trigger.Event}:{trigger.OffsetHours}:{string.Join(',', trigger.Days.Order())}"))
            .Concat(draft.Routines.Select(item => string.Create(CultureInfo.InvariantCulture, $"{item.Routine.Event}:{item.Routine.Days}:{item.Routine.Hours}")))
            .Order(StringComparer.Ordinal);
        return new AgentDraftShape(
            definition.Steps.Count(step => step.Kind == AgentStepKind.Agent),
            definition.Steps.Count(step => step.Kind == AgentStepKind.Confirm),
            definition.Steps.Count,
            string.Join('|', starts),
            definition.Triggers.Select(trigger => trigger.Time).FirstOrDefault(time => !string.IsNullOrEmpty(time)),
            draft.Routines.SelectMany(item => item.Routine.Actions).Sum(action => action.Message?.Body.Length ?? 0));
    }
}
