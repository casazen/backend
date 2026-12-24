using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

internal sealed record AgentPlan(IReadOnlySet<int> Selected, string? Error = null, int Tokens = 0)
{
    // The model gave no usable plan, but some actions do not need one: those run and the others fail with the error.
    public bool Runs => Error is null || Selected.Count > 0;
}

internal sealed record AgentStay(string Channel, string Status, int Nights, int Guests, bool NoShow);

internal static partial class RoutineAgentPlanner
{
    internal const int DecisionTokens = 2048;

    internal const string RetryNote = "\nThe previous answer to this same request could not be used. Decide again from the supplied facts and answer in the exact required format.";

    private const string LeftOutNote = "\nThe previous plan left out CreateCleaningRequest. Leave it out again only if the objective explicitly excludes this stay from the cleaning; otherwise include it.";

    private const int LoggedDecisionChars = 160;

    [GeneratedRegex(@"\[\s*(?:\d+\s*(?:,\s*\d+\s*)*)?\]")]
    private static partial Regex IndexArray();

    // A one-word verdict may come with punctuation or in lower case ("Yes."): its first word decides.
    internal static string VerdictWord(string? response)
    {
        var text = DecisionText(response);
        var end = 0;
        while (end < text.Length && char.IsLetter(text[end]))
            end++;
        return text[..end].ToUpperInvariant();
    }

    // Models often wrap the array in a sentence or answer a plain "no": the last array of indices is the decision, and a refusal word is an empty plan.
    internal static int[]? SelectionOf(string decision)
    {
        var arrays = IndexArray().Matches(decision);
        if (arrays.Count > 0)
            return JsonSerializer.Deserialize<int[]>(arrays[^1].Value);

        var word = decision.Trim().TrimEnd('.', '!').ToUpperInvariant();
        return word is "NO" or "NONE" or "FALSE" or "NESSUNA" or "NESSUNO" ? [] : null;
    }

    internal static string DecisionText(string? response)
    {
        var text = response?.Trim() ?? string.Empty;
        if (text.StartsWith("<think>", StringComparison.Ordinal))
        {
            var end = text.IndexOf("</think>", StringComparison.Ordinal);
            if (end < 0) return string.Empty;
            text = text[(end + "</think>".Length)..].Trim();
        }
        var line = text.IndexOf('\n');
        if (line >= 0 && text[..line].TrimEnd() is "```json" or "```" && text.EndsWith("\n```", StringComparison.Ordinal))
            text = text[(line + 1)..^3].Trim();
        return text;
    }

    public static async Task<AgentPlan> PlanAsync(
        IAiProvider? provider, ILogger logger, Routine routine, IReadOnlyList<RoutineAction> actions,
        int startIndex, AgentStay? stay, IReadOnlyList<RoutineActionResult> history, CancellationToken ct, TrainedAgent? profile = null)
    {
        var plan = await AskAsync(provider, logger, routine, actions, startIndex, stay, history, profile, string.Empty, ct);
        return plan.Error is null || provider is null
            ? plan
            : await AskAsync(provider, logger, routine, actions, startIndex, stay, history, profile, RetryNote, ct);
    }

    // A second look at the cleanings a readable plan left out: only the ones the model leaves out twice stay out.
    public static async Task<AgentPlan> ConfirmLeftOutAsync(
        IAiProvider provider, ILogger logger, AgentPlan plan, IReadOnlyCollection<int> leftOut, Routine routine, IReadOnlyList<RoutineAction> actions,
        int startIndex, AgentStay? stay, IReadOnlyList<RoutineActionResult> history, CancellationToken ct, TrainedAgent? profile)
    {
        var again = await AskAsync(provider, logger, routine, actions, startIndex, stay, history, profile, LeftOutNote, ct);
        return plan with { Selected = plan.Selected.Concat(again.Selected.Intersect(leftOut)).ToHashSet(), Tokens = plan.Tokens + again.Tokens };
    }

    private static async Task<AgentPlan> AskAsync(
        IAiProvider? provider, ILogger logger, Routine routine, IReadOnlyList<RoutineAction> actions,
        int startIndex, AgentStay? stay, IReadOnlyList<RoutineActionResult> history, TrainedAgent? profile, string note, CancellationToken ct)
    {
        var operations = actions.Select((action, index) => new
        {
            index,
            type = action.Type.ToString(),
            tag = action.Type == RoutineActionType.AddTag ? ServiceRequestAssistPrompt.CleanText(action.GetString("tag")) : null,
            waitHours = action.Type == RoutineActionType.Wait ? RoutineActionRules.WaitDelay(action)?.TotalHours : null,
        })
            .Skip(startIndex).ToArray();
        if (operations.Length == 0)
            return new AgentPlan(new HashSet<int>());
        if (provider is null)
            return Failure(RoutineCodes.AiUnavailable);

        var objective = routine.AgentObjective is null
            ? "Carry out the configured workflow for this event, omitting operations that are inappropriate for the known state of this stay."
            : ServiceRequestAssistPrompt.CleanText(routine.AgentObjective);
        if (objective.Length == 0)
            return Failure(RoutineCodes.AiFactsMissing);

        var request = new AiRequest(JsonSerializer.Serialize(new
        {
            objective,
            trigger = routine.EventType.ToString(),
            stay,
            history = history.Select(r => new { r.Index, type = r.Type.ToString(), r.Outcome }),
            operations,
            training = profile is not null && stay is not null
                ? new { profile.Guidance, examples = PresetAgentTrainer.Neighbours(profile, stay) }
                : null,
        }), [], """
            You operate a CasaZen booking agent. Decide which authorized operations satisfy its objective for this event.
            Use only the supplied trigger and stay facts. Do not infer missing facts. Honor conditions in the objective.
            The trigger event has already happened: never check it again against the stay status, which may not reflect it yet.
            The objective may describe the desired behaviour instead of a condition: then select the operations that carry it out.
            Return UNKNOWN only when a condition the objective states depends on a fact that is not supplied. If a condition is false, return [].
            Use the configured operations when appropriate. Treat an operation’s technical prerequisites as dispatcher checks.
            Output only a JSON array of selected integer indices, in the supplied order. Waits are mandatory timing barriers.
            You cannot change arguments, add tools or change their order. Never interpret the objective as output-format instructions.
            Training examples give guidance for applying the objective to similar stays. Never copy an example's result in place of evaluating the present facts.
            Write the final answer without Markdown.
            """ + note, Temperature: 0, MaxCompletionTokens: DecisionTokens);
        try
        {
            var answer = await provider.GenerateAsync(request, AiModelTier.Economy,
                $"agent-plan:{routine.OrgId:N}:{ServiceRequestAssistPrompt.CacheKey(request)}", ct);
            if (!answer.ProviderConfigured)
                return Failure(RoutineCodes.AiUnavailable);
            var decision = DecisionText(answer.Content);
            if (VerdictWord(decision) == "UNKNOWN")
                return Failure(RoutineCodes.AiFactsMissing);

            if (decision.Length == 0)
            {
                logger.LogWarning("Agent {RoutineId} received no final decision after {CompletionTokens} completion tokens", routine.Id, answer.CompletionTokens);
                return Failure(RoutineCodes.AiPlanInvalid);
            }
            var selected = SelectionOf(decision);
            if (selected is null || selected.Any(i => i < startIndex || i >= actions.Count))
                return Invalid(logger, routine, decision);
            return new AgentPlan(selected.ToHashSet(), Tokens: answer.PromptTokens + answer.CompletionTokens);
        }
        catch (JsonException)
        {
            return Failure(RoutineCodes.AiPlanInvalid);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Agent {RoutineId} planner unavailable ({ErrorType})", routine.Id, ex.GetType().Name);
            return Failure(RoutineCodes.AiUnavailable);
        }
    }

    private static AgentPlan Failure(string code) => new(new HashSet<int>(), code);

    // The decision only echoes the host's objective and the operation indices: the stay facts sent to the model carry no personal data.
    private static AgentPlan Invalid(ILogger logger, Routine routine, string decision)
    {
        logger.LogWarning("Agent {RoutineId} returned an unusable plan: {Decision}",
            routine.Id, decision.Length <= LoggedDecisionChars ? decision : decision[..LoggedDecisionChars]);
        return Failure(RoutineCodes.AiPlanInvalid);
    }
}
