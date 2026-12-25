using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>What comes out of the work done now: an answer of the model still to be read, a write that waits for the yes, or the AI that did not answer.</summary>
internal sealed record BuilderWork(AgentRequestState State, ActionAnswer? Answer = null, BuilderFailure Failure = BuilderFailure.None)
{
    public bool WaitsForYes => State.Action is { ApprovedAt: null };
}

/// <summary>
/// Does something now, once, with the same functions the flows use and through the same doors. The reads run by themselves; every write is tried first with no effect, shown, and
/// done only after the yes of the person.
/// </summary>
public sealed class BuilderActions(IAgentToolRunner runner, IAgentToolCatalog catalog, IAgentTextRenderer texts, BuilderModel model, IOptions<AgentBuilderOptions> options)
{
    private const int MaxTurns = 12;
    private const int MaxInvalid = 2;
    private const int MaxResultLength = 12_000;

    private static readonly string Currency = new AgentFlowLimits().Currency;
    private static readonly IReadOnlyDictionary<string, string> NoFacts = new Dictionary<string, string>();

    internal async Task<BuilderWork> GoOnAsync(BuilderContext context, Guid requestId, string? wish, CancellationToken ct)
    {
        var state = context.State;
        var system = BuilderPrompts.Act(context, context.MayAsk(options.Value.MaxQuestions));
        var invalid = 0;
        for (var call = 0; call <= options.Value.MaxToolCalls && invalid <= MaxInvalid; call++)
        {
            // The last time it is offered no function: it has to say something with what it knows.
            var tools = call == options.Value.MaxToolCalls ? [] : context.Abilities.Tools;
            var reply = await model.DecideAsync(context.OrgId, system, Messages(context, state, wish), tools, BuilderSchemas.Action, context.Purpose, ct);
            if (reply is { Kind: AgentModelReplyKind.Structured, Arguments: { } json } && BuilderModel.ReadAnswer<ActionAnswer>(json) is { } answer)
                return new BuilderWork(state, answer);

            if (reply is not { Kind: AgentModelReplyKind.ToolCall, ToolName: { } name, Arguments: { } arguments } || context.Abilities.Find(name) is not { } tool)
            {
                if (BuilderModel.FailureOf(reply) is var failure and not BuilderFailure.Unusable)
                    return new BuilderWork(state, Failure: failure);
                invalid++;
                continue;
            }

            var callId = string.Create(CultureInfo.InvariantCulture, $"call_{state.Turns.Count + 1}");
            if (context.Refs.InInput(arguments) is not { } input)
            {
                state = With(state, new AgentTurn(callId, name, arguments, AgentJson.ToElement(new { error = "a value is hidden or is not one of the known ones: ask the person" })));
                invalid++;
                continue;
            }

            if (tool.Effect == AgentToolEffect.Read)
            {
                var read = await runner.RunAsync(name, CallOf(context, AgentRequestAction.KeyOf(requestId, state.Actions), input, dryRun: false), LimitsOf(context), ct);
                state = With(state, new AgentTurn(callId, name, arguments, ResultOf(read)));
                continue;
            }

            var preview = await runner.RunAsync(name, CallOf(context, AgentRequestAction.KeyOf(requestId, state.Actions + 1), input, dryRun: true), LimitsOf(context), ct);
            if (preview.Outcome is AgentStepOutcome.Ok or AgentStepOutcome.NeedsConfirmation)
                return new BuilderWork(Ask(context, requestId, state, tool, input, arguments, preview));

            state = With(state, new AgentTurn(callId, name, arguments, ResultOf(preview)));
            invalid++;
        }

        return new BuilderWork(state, Failure: BuilderFailure.Unusable);
    }

    /// <summary>Carries out what the person said yes to. The yes is already saved: the runner reads it from there and not from here.</summary>
    /// <returns>The result, and the conversation that goes on from it. The action stays open when nobody knows how it ended: the same key finds out.</returns>
    internal async Task<(AgentToolResult Result, AgentRequestState State)> CarryOutAsync(BuilderContext context, Guid requestId, CancellationToken ct)
    {
        var state = context.State;
        var action = state.Action!;
        var result = await runner.RunAsync(action.Tool, CallOf(context, action.Key, action.Input, dryRun: false), LimitsOf(context), ct);
        if (result.Outcome == AgentStepOutcome.Failed)
            return (result, state);

        // Between the question and the yes the price went up: the yes was for the other one.
        if (result.Outcome == AgentStepOutcome.NeedsConfirmation && context.Abilities.Find(action.Tool) is { } tool)
            return (result, Ask(context, requestId, state with { Action = null }, tool, action.Input, action.Written, result));

        var callId = string.Create(CultureInfo.InvariantCulture, $"call_{state.Turns.Count + 1}");
        return (result, With(state with { Action = null }, new AgentTurn(callId, action.Tool, action.Written ?? AgentJson.Empty, ResultOf(result))));
    }

    /// <summary>The page of what was done, when the function says where it is.</summary>
    internal static string? PageOf(AgentToolResult result) =>
        result.Evidence?.Select(evidence => evidence.Reference).FirstOrDefault(reference => reference.StartsWith("/app/", StringComparison.Ordinal) && !reference.Contains("//", StringComparison.Ordinal) && !reference.Contains('\\'));

    // No word of this question is of the model: the function wrote its values, from what will really be used, and CasaZen the sentence.
    private AgentRequestState Ask(BuilderContext context, Guid requestId, AgentRequestState state, AgentToolDescriptor tool, JsonElement input, JsonElement? written, AgentToolResult preview)
    {
        var number = state.Actions + 1;
        var facts = preview.Confirmation?.Facts ?? NoFacts;
        var action = new AgentRequestAction(
            tool.Name, input, AgentToolInput.Fingerprint(tool, input), AgentRequestAction.KeyOf(requestId, number), preview.Confirmation?.Amount, preview.Confirmation?.Currency)
        {
            Written = written,
        };
        var code = preview.Confirmation?.Code is { Length: > 0 } own and not (AgentReasons.ToolNeedsConfirmation or AgentReasons.ToolAmountOverLimit) ? own : tool.Name;
        var asks = texts.Question(new AgentQuestion(code, facts, []));
        var isWritten = asks.Title != texts.Question(new AgentQuestion(string.Empty, NoFacts, [])).Title;

        var amount = AmountOf(action, Currency);
        var known = isWritten
            ? NamesIn(context, input).Append(amount).OfType<string>().Where(part => !$"{asks.Title} {asks.Detail}".Contains(part, StringComparison.OrdinalIgnoreCase))
            : new[] { NameOf(tool.Name) }.Concat(NamesIn(context, input)).Concat(DaysIn(input)).Append(amount).OfType<string>();
        var detail = string.Join(" · ", known.Distinct(StringComparer.CurrentCultureIgnoreCase));
        return state.Said(AgentRequestMessage.Casazen, isWritten ? asks.Detail ?? string.Empty : string.Empty) with
        {
            Action = action,
            Actions = number,
            Names = WithGuest(state.Names, facts),
            Question = new AgentRequestQuestion(isWritten ? asks.Title : AgentBuilderTexts.Of("ConfirmAction"), AgentRequestQuestionKind.Choice, AgentRequestQuestionPurpose.Confirm)
            {
                Options = [new AgentRequestOption(BuilderKeys.Yes, AgentBuilderTexts.Of("OptionYes"), detail.Length > 0 ? detail : null), new AgentRequestOption(BuilderKeys.No, AgentBuilderTexts.Of("OptionNo"))],
                AllowText = true,
            },
        };
    }

    // The question can name a guest the person never named: from here on the model has to read a reference in its place.
    private static IReadOnlyList<AgentRequestName> WithGuest(IReadOnlyList<AgentRequestName> names, IReadOnlyDictionary<string, string> facts) =>
        facts.TryGetValue("guest", out var guest) && guest.Length > 0 && !names.Any(name => string.Equals(name.Label, guest, StringComparison.OrdinalIgnoreCase))
            ? [.. names, new AgentRequestName(AgentRequestNameKind.Guest, guest, null, guest)]
            : names;

    private string? NameOf(string tool) => texts.Tool(tool) is var name && name != tool ? name : null;

    private static string? AmountOf(AgentRequestAction action, string currency) =>
        action.Amount is { } amount ? AgentAmounts.Format(amount, action.Currency ?? currency) : null;

    private static IEnumerable<string> NamesIn(BuilderContext context, JsonElement input)
    {
        var known = context.State.Names.Concat(context.Places.Houses).Concat(context.Places.Suppliers).Concat(context.Places.Colleagues).Concat(context.Places.Owners)
            .Where(name => name.Id is not null)
            .GroupBy(name => name.Id!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Label, StringComparer.OrdinalIgnoreCase);
        return Strings(input).Select(value => known.GetValueOrDefault(value)).OfType<string>().Distinct(StringComparer.CurrentCulture);
    }

    private static IEnumerable<string> DaysIn(JsonElement input) => Strings(input)
        .Select(value => value.Length >= 10 && value[4] == '-' && DateOnly.TryParseExact(value[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day.ToString("d MMMM yyyy", CultureInfo.CurrentUICulture)
            : null)
        .OfType<string>()
        .Distinct(StringComparer.Ordinal);

    private static IEnumerable<string> Strings(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => [value.GetString()!],
        JsonValueKind.Array => value.EnumerateArray().SelectMany(Strings),
        JsonValueKind.Object => value.EnumerateObject().SelectMany(member => Strings(member.Value)),
        _ => [],
    };

    private static List<AgentModelMessage> Messages(BuilderContext context, AgentRequestState state, string? wish)
    {
        var messages = new List<AgentModelMessage>
        {
            new(AgentModelRole.User, AgentJson.Serialize(new
            {
                today = context.Today(),
                wish,
                conversation = context.Conversation(),
                known = context.KnownNames(withIds: true),
                files = context.Files(),
                place = context.Place(),
            })),
        };
        foreach (var turn in state.Turns)
        {
            messages.Add(new AgentModelMessage(AgentModelRole.Assistant, string.Empty, turn.CallId, turn.Tool, turn.Arguments.GetRawText()));
            messages.Add(new AgentModelMessage(AgentModelRole.Tool, turn.Result.GetRawText(), turn.CallId, turn.Tool));
        }

        return messages;
    }

    // Every write asks, whatever the amount and the way of working of the organization: nobody gave this one a permission yet. The highest amount is a limit of the flows: here it would
    // only take the place of the question of the function, which knows more, for example that a card is charged.
    private AgentExecutionLimits LimitsOf(BuilderContext context) => new(
        options.Value.MaxToolCalls, options.Value.MaxOutputTokens, decimal.MaxValue, Currency, AgentAutonomy.Ask,
        [.. context.Abilities.Tools.Select(tool => tool.Name).Where(name => catalog.Find(name) is not null)], context.Abilities.Reach.PropertyIds is { } houses ? [.. houses] : null);

    private static AgentToolCall CallOf(BuilderContext context, string key, JsonElement input, bool dryRun) => new(context.OrgId, context.UserId, null, key, input, dryRun) { AskedNow = true };

    private static JsonElement ResultOf(AgentToolResult result)
    {
        var written = AgentJson.ToElement(new { outcome = result.Outcome, reason = result.ReasonCode, output = result.Output });
        return written.GetRawText().Length <= MaxResultLength
            ? written
            : AgentJson.ToElement(new { outcome = result.Outcome, reason = result.ReasonCode, note = "the answer is too long: ask for less, for example fewer days", start = result.Output!.Value.GetRawText()[..(MaxResultLength / 2)] });
    }

    private static AgentRequestState With(AgentRequestState state, AgentTurn turn) => state with { Turns = [.. state.Turns.TakeLast(MaxTurns - 1), turn] };
}
