using System.Text.Json.Nodes;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents;
using Casazen.Infrastructure.Agents.Services.Builder;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>What came out of a request, short enough to be read in a row of a query. It is written only for invented businesses.</summary>
internal static class EvaluationAnswer
{
    private const int MostCode = 1500;

    public static string Of(string outcome, AgentRequestView view)
    {
        var state = view.State;
        var proposal = state.Proposal;
        return BuilderFlowText.Compact(new
        {
            outcome,
            name = proposal?.Name,
            words = proposal?.Words,
            starts = proposal?.Definition.Triggers.Select(BuilderFlowText.StartOf),
            maxAmount = proposal?.Definition.Limits?.MaxAmount,
            checks = proposal?.Definition.Goal?.Checks,
            steps = proposal?.Definition.Steps.Select(step => new
            {
                step.Key,
                kind = step.Kind.ToString().ToLowerInvariant(),
                uses = step.Tools,
                step.Target,
                step.After,
                step.When,
                why = proposal.Why.GetValueOrDefault(step.Key),
                message = step.Message,
                code = proposal.Scripts.FirstOrDefault(script => script.StepKey == step.Key)?.Code is { } code ? code[..Math.Min(code.Length, MostCode)] : null,
            }),
            routines = proposal?.Routines.Select(draft => new { draft.Routine.Name, @event = draft.Routine.Event.ToString(), actions = draft.Routine.Actions.Select(action => action.Type.ToString()) }),
            question = state.Question is { } question ? new { question.Text, options = question.Options.Select(option => option.Label) } : null,
            missing = state.Gap?.Missing,
            gap = state.Gap?.Title,
            action = state.Action?.Tool,
            page = state.Result?.Url,
            already = state.Match?.Name,
            says = state.Messages.LastOrDefault(message => message.From == AgentRequestMessage.Casazen)?.Text,
        });
    }

    public static string? With(string? answer, EvaluationAfter after)
    {
        if (JsonNode.Parse(answer ?? "{}") is not JsonObject told)
            return answer;

        told["after"] = AgentJson.Serialize(new { ends = after.Ends, done = after.Done }) is { } lived ? JsonNode.Parse(lived) : null;
        return told.ToJsonString(AgentJson.Options);
    }
}
