using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Steps.Pilots;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Steps;

/// <summary>
/// A specialist of the flow: it asks the model for one action, the engine saves it, and the next call carries it out. Choosing and doing are two moments so that a restart in
/// between does the action that was chosen, instead of asking again and doing another one.
/// </summary>
public sealed class AgentStepExecutor(
    IEnumerable<IAgentModel> models,
    IAgentToolCatalog catalog,
    IAgentToolRunner runner,
    IAgentSkillCatalog skills,
    IAgentSubjects subjects,
    IOptions<AgentEngineOptions> options,
    IAgentMemory? recall = null,
    AgentFlowBudget? budget = null,
    AgentStepWays? ways = null) : IAgentStepExecutor
{
    private const int MaxReasonLength = 200;
    private const int MaxSummaryLength = 600;

    // The codes the model gives for an answer that is not usable: asking again may be enough. Every other code is about the service.
    private static readonly HashSet<string> InvalidAnswerCodes = new(StringComparer.Ordinal)
    {
        "malformed_response", "unknown_tool", "invalid_arguments", "invalid_answer", "empty_answer",
    };

    private const string AnswerSchema =
        """
        {
          "type": "object",
          "properties": {
            "status": { "type": "string", "enum": ["done", "rejected", "needsPerson"] },
            "reason": { "type": "string", "maxLength": 200 },
            "summary": { "type": "string", "maxLength": 600 },
            "output": { "type": "object" }
          },
          "required": ["status", "summary"],
          "additionalProperties": false
        }
        """;

    private static readonly string AnswerOutline = AgentJsonSchema.Parse(AnswerSchema).Outline();

    public AgentStepKind Kind => AgentStepKind.Agent;

    public Task<AgentStepResult> ExecuteAsync(AgentStepContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Memory.Pending is { } pending ? ActAsync(context, pending, ct) : DecideAsync(context, ct);
    }

    private async Task<AgentStepResult> DecideAsync(AgentStepContext context, CancellationToken ct)
    {
        var memory = context.Memory;
        if (context.Answer is { } answer)
        {
            switch (answer.Option)
            {
                case AgentAnswerOptions.Expired:
                    return AgentStepResult.ToPerson(AgentReasons.ConfirmExpired);
                case AgentAnswerOptions.Reject:
                    return AgentStepResult.ToPerson(AgentReasons.TakenOver);
                case AgentAnswerOptions.Approve when answer.Value is { ValueKind: JsonValueKind.String } text:
                    memory.Tell($"{AgentPilotCase.PersonAnswered}{text.GetString()}");
                    memory.Answers.Add(text.GetString()!);
                    break;
            }

            // After a wait the world may have moved: the same reading is worth doing again.
            memory.Reads.Clear();
        }

        var about = AgentStepRecall.AboutOf(context.Definition, context.Step);
        var memories = recall is null ? [] : AgentStepRecall.For(about, await recall.RecallAsync(context.OrgId, new AgentMemoryQuery(context.Subject, context.FlowId, about, context.DryRun), ct));
        if (memory.InvalidAnswers == 0)
        {
            var known = new AgentPilotCase(context, memories, catalog);
            if (AgentStepPilots.NextOf(known) is { } move && Follow(context, move) is { } done)
                return done;
            if (ways?.NextOf(context, memories, known.Language) is { } usual && Follow(context, usual) is { } same)
                return same;
        }

        if (context.TokensLeft <= 0)
            return AgentStepResult.ToPerson(AgentReasons.TokenLimit);
        if (context.AiDecisionsLeft <= 0)
            return AgentStepResult.ToPerson(AgentReasons.DecisionLimit);
        if (models.LastOrDefault() is not { } model)
            return AgentStepResult.ToPerson(AgentReasons.AiUnavailable);
        // A trial somebody asked for has no run and is not the work of the flow. The runs of a flow on trial are.
        if (budget is not null && context.RunId is not null && !await budget.HasRoomAsync(context.OrgId, context.FlowId, ct))
            return AgentStepResult.ToPerson(AgentReasons.FlowDayLimit);

        var (system, messages) = (AgentStepPrompt.SystemOf(context.Step, skills), AgentStepPrompt.MessagesOf(context, memories));
        var tools = ToolsOf(context);
        var size = SizeOf(system, messages);
        var whole = size + tools.Sum(tool => AiTokenEstimator.Estimate(tool.Description) + AiTokenEstimator.Estimate(tool.InputSchema));
        if (size >= context.TokensLeft)
            return AgentStepResult.ToPerson(AgentReasons.TokenLimit);

        // Another action would need another answer after it: with no room for both, the only useful thing left to ask is how it ends.
        if (whole * 2 >= context.TokensLeft)
        {
            messages.Add(new AgentModelMessage(AgentModelRole.User, "There is no room for another action. Answer with the final JSON now: \"needsPerson\" when something is still to be done, and say what."));
            tools = [];
        }

        var shield = AgentPromptShield.From(memory.Shield);
        shield.Know(await subjects.PeopleAsync(context.OrgId, context.Subject, ct));
        AgentModelReply reply;
        using (AgentPromptShield.Enter(shield))
        {
            reply = await model.DecideAsync(
                new AgentModelRequest(
                    context.OrgId, system, messages, tools, AnswerSchema, AiModelTier.Standard, Math.Min(options.Value.MaxOutputTokensPerDecision, context.TokensLeft), context.TokenPurpose)
                {
                    ResponseOutline = AnswerOutline,
                    Label = new AgentModelCallLabel(context.RunId, "step", memory.InvalidAnswers + 1),
                },
                ct);
        }

        memory.Shield = shield.Save();
        return Read(context, reply, shield) with { Tokens = reply.PromptTokens + reply.CompletionTokens, AiDecisions = 1 };
    }

    // What the rules of the step already say. An action already done is not done again: whoever has to find another way is the AI.
    private AgentStepResult? Follow(AgentStepContext context, AgentPilotMove move)
    {
        var memory = context.Memory;
        if (move.Tool is not { } name)
        {
            memory.Tell(null);
            return Finish(context, new Final(move.Status, Final.Cut(move.Summary, MaxReasonLength), move.Summary, move.Content));
        }

        if (!context.Limits.AllowedTools.Contains(name, StringComparer.Ordinal) || catalog.Find(name, context.Limits.VersionOf(name))?.Descriptor is not { } tool || move.Content is not { } input)
            return null;
        if (!DoneOf(memory, tool).Add(AgentToolInput.Fingerprint(tool, input)))
            return null;

        memory.Pending = new AgentPendingAction(NextCallId(memory), name, input, ByCode: true);
        return new AgentStepResult(AgentStepProgress.Decided, AgentStepOutcome.Ok, AgentReasons.Done);
    }

    private List<AgentToolDescriptor> ToolsOf(AgentStepContext context)
    {
        var closes = AgentClosing.IsPossible(context.Definition, context.Step.Key);
        return
        [
            .. context.Limits.AllowedTools.Take(AgentFlowDefinitionValidator.MaxToolsPerAgent)
                .Select(name => catalog.Find(name, context.Limits.VersionOf(name))?.Descriptor)
                .OfType<AgentToolDescriptor>()
                .Select(tool => closes ? AgentClosing.OfferedIn(tool) : tool),
        ];
    }

    private static long SizeOf(string system, IEnumerable<AgentModelMessage> messages) =>
        AiTokenEstimator.Estimate(system) + messages.Sum(message => AiTokenEstimator.Estimate(message.Content) + AiTokenEstimator.Estimate(message.ToolArguments));

    private static HashSet<string> DoneOf(AgentStepMemory memory, AgentToolDescriptor tool) => tool.Effect == AgentToolEffect.Read ? memory.Reads : memory.Writes;

    private static string NextCallId(AgentStepMemory memory) => string.Create(CultureInfo.InvariantCulture, $"call_{memory.Turns.Count + 1}");

    private AgentStepResult Read(AgentStepContext context, AgentModelReply reply, AgentPromptShield shield)
    {
        if (WithoutAnswer(reply) is { } trouble)
            return trouble;

        var memory = context.Memory;
        switch (reply.Kind)
        {
            case AgentModelReplyKind.ToolCall when reply.ToolName is { } name && catalog.Find(name, context.Limits.VersionOf(name)) is { } tool && context.Limits.AllowedTools.Contains(name, StringComparer.Ordinal):
                var (input, closing) = AgentClosing.Split(reply.Arguments ?? AgentJson.Empty);
                if (!DoneOf(memory, tool.Descriptor).Add(AgentToolInput.Fingerprint(tool.Descriptor, input)))
                {
                    if (AlreadyRead(memory, tool.Descriptor, input))
                        return new AgentStepResult(AgentStepProgress.Decided, AgentStepOutcome.Ok, AgentReasons.AiDecided);

                    return AgentStepResult.ToPerson(AgentReasons.SameAction) with { Tool = name, ToolVersion = tool.Descriptor.Version, Input = input };
                }

                memory.InvalidAnswers = 0;
                memory.Pending = new AgentPendingAction(
                    reply.ToolCallId is { Length: > 0 } id ? id : NextCallId(memory), name, input,
                    Closing: closing is null || AgentCitations.Write(closing, AgentCitations.Of(memory.Turns.Select(turn => turn.Result))) is not { } words ? null : Final.Cut(shield.ForPeople(words), MaxSummaryLength));
                return new AgentStepResult(AgentStepProgress.Decided, AgentStepOutcome.Ok, AgentReasons.AiDecided);

            case AgentModelReplyKind.Structured when reply.Arguments is { } json && Final.From(json, shield) is { } said && WithAmounts(memory, said) is { } final:
                memory.InvalidAnswers = 0;
                memory.Tell(null);
                return Finish(context, final);

            default:
                memory.InvalidAnswers++;
                return memory.InvalidAnswers > 1
                    ? AgentStepResult.ToPerson(AgentReasons.AiAnswerInvalid)
                    : new AgentStepResult(AgentStepProgress.Decided, AgentStepOutcome.Ok, AgentReasons.AiAnswerInvalid);
        }
    }

    // The service is what is missing, not a better answer: waiting or a person may help, asking in another way does not.
    private static AgentStepResult? WithoutAnswer(AgentModelReply? reply) => reply switch
    {
        { Kind: AgentModelReplyKind.OutOfCredit } => AgentStepResult.ToPerson(AgentReasons.AiOutOfCredit),
        { Kind: AgentModelReplyKind.Unavailable } when reply.Text is null || !InvalidAnswerCodes.Contains(reply.Text) =>
            reply.ProviderConfigured ? AgentStepResult.Fail(AgentReasons.AiUnavailable, transient: true) : AgentStepResult.ToPerson(AgentReasons.AiUnavailable),
        _ => null,
    };

    // The code read it before asking, and the AI did not notice: it is told once. After that it is going round in circles.
    private static bool AlreadyRead(AgentStepMemory memory, AgentToolDescriptor tool, JsonElement input)
    {
        var index = tool.Effect != AgentToolEffect.Read ? -1 : memory.Turns.FindLastIndex(turn => turn.ByCode && turn.Tool == tool.Name && JsonElement.DeepEquals(turn.Arguments, input));
        if (index < 0)
            return false;

        memory.Turns[index] = memory.Turns[index] with { ByCode = false };
        memory.Tell($"{tool.Name} was already read with this input: its result is above. Go on from it.");
        return true;
    }

    // The amounts of the accounts are put in by the code: an answer that writes one by itself is asked again.
    private static Final? WithAmounts(AgentStepMemory memory, Final said)
    {
        var results = memory.Turns.Select(turn => turn.Result).ToList();
        var known = AgentCitations.Of(results);
        if (known.Count == 0)
            return said;

        var output = said.Output is { } values ? AgentCitations.Write(values, known, AgentCitations.NumbersIn(results)) : null;
        return (said.Output is null || output is not null) && AgentCitations.Write(said.Reason, known) is { } reason && AgentCitations.Write(said.Summary, known) is { } summary
            ? said with { Reason = reason, Summary = summary, Output = output }
            : null;
    }

    private static AgentStepResult Finish(AgentStepContext context, Final final)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["reason"] = final.Reason };
        switch (final.Status)
        {
            case "done":
                return AgentStepResult.Done(AgentReasons.Done, AgentJson.ToElement(new { summary = final.Summary, output = final.Output })) with { Facts = facts };
            case "rejected":
                return new AgentStepResult(AgentStepProgress.Rejected, AgentStepOutcome.Rejected, AgentReasons.AiRejected) { Facts = facts };
            default:
                if (context.DryRun)
                    return AgentStepResult.ToPerson(AgentReasons.AiAsksPerson) with { Facts = facts };

                return AgentStepResult.Suspend(
                    new AgentWaitRequest(AgentWaitKind.Reply, AgentReasons.AiAsksPerson)
                    {
                        Question = new AgentQuestion(
                            AgentReasons.AiAsksPerson,
                            new Dictionary<string, string>(StringComparer.Ordinal) { ["flow"] = context.FlowName },
                            [new AgentQuestionOption(AgentAnswerOptions.Approve, Primary: true), new AgentQuestionOption(AgentAnswerOptions.Reject)])
                        {
                            Detail = final.Summary,
                            Input = new AgentQuestionInput(AgentQuestionInput.TextKind),
                        },
                    },
                    AgentStepOutcome.NeedsConfirmation) with
                { Facts = facts };
        }
    }

    private async Task<AgentStepResult> ActAsync(AgentStepContext context, AgentPendingAction pending, CancellationToken ct)
    {
        var memory = context.Memory;
        if (catalog.Find(pending.Tool, context.Limits.VersionOf(pending.Tool))?.Descriptor is not { } tool)
            return AgentStepResult.ToPerson(AgentReasons.ToolUnknown) with { Tool = pending.Tool, Input = pending.Arguments };

        AgentStepResult About(AgentStepResult result) => result with { Tool = tool.Name, ToolVersion = tool.Version, Input = pending.Arguments };

        // The answer of a person comes hours later: whatever it is, the case is worth reading again.
        if (context.Answer is not null)
            memory.Reads.Clear();
        switch (context.Answer)
        {
            case { Kind: AgentWaitKind.Confirmation, Option: AgentAnswerOptions.Expired }:
                return About(AgentStepResult.ToPerson(AgentReasons.ConfirmExpired));
            case { Kind: AgentWaitKind.Confirmation, Option: AgentAnswerOptions.Reject }:
                Remember(memory, pending, new AgentToolResult(AgentStepOutcome.Rejected, AgentReasons.ConfirmRejected));
                memory.Tell("The person said no to your last action. Do not propose it again: choose another one, or stop.");
                return About(new AgentStepResult(AgentStepProgress.Again, AgentStepOutcome.Rejected, AgentReasons.ConfirmRejected) { Changed = false });
            case { Kind: AgentWaitKind.Confirmation, Option: AgentAnswerOptions.Approve, Value: { ValueKind: JsonValueKind.Number } value }
                when pending.AskedAmount is { } asked && value.GetDecimal() is var most && most < asked:
                Remember(memory, pending, new AgentToolResult(AgentStepOutcome.Rejected, AgentReasons.LimitedByPerson));
                memory.Tell(string.Create(CultureInfo.InvariantCulture, $"The person accepts at most {most} {context.Limits.Currency} for this. Go on within this amount."));
                return About(new AgentStepResult(AgentStepProgress.Again, AgentStepOutcome.Ok, AgentReasons.LimitedByPerson)
                {
                    Facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["amount"] = AgentAmounts.Format(most, context.Limits.Currency) },
                });
        }

        var result = await runner.RunAsync(
            tool.Name, new AgentToolCall(context.OrgId, context.UserId, context.RunId, context.IdempotencyKey, pending.Arguments, context.DryRun) { OfAJob = context.Subject.Job() is not null },
            context.Limits, ct);
        var facts = result.Confirmation?.Facts ?? new Dictionary<string, string>();
        var evidence = result.Evidence ?? [];
        switch (result.Outcome)
        {
            case AgentStepOutcome.NeedsConfirmation when !context.DryRun:
                memory.Pending = pending with { AskedAmount = result.Confirmation?.Amount };
                return About(AgentStepResult.Suspend(AgentToolInput.ConfirmationWait(tool, pending.Arguments, result), AgentStepOutcome.NeedsConfirmation) with { Facts = facts });

            case AgentStepOutcome.Failed when result.ReasonCode is AgentReasons.ToolBusy or AgentReasons.ToolUnavailable:
                return About(AgentStepResult.Fail(result.ReasonCode, transient: true));

            // It stays the action to do: who resumes the run does it again with the same key, which cannot write twice.
            case AgentStepOutcome.Failed:
                return About(AgentStepResult.Fail(result.ReasonCode));

            // Nothing the model can put right by itself: a person has to give the permission, the module or the flag.
            case AgentStepOutcome.Rejected when result.ReasonCode is AgentReasons.ToolForbidden or AgentReasons.ToolModuleMissing or AgentReasons.ToolDisabled:
                return About(AgentStepResult.ToPerson(result.ReasonCode));

            // The action needed the AI to read a text, and nobody answered: it stays the one to do.
            case AgentStepOutcome.Rejected when WithoutAnswer(AgentSpending.Unanswered) is { } trouble:
                return About(trouble);

            // The same when the tokens of the run or of the day were over before the reading.
            case AgentStepOutcome.Rejected when AgentSpending.Stopped is { } limit:
                return About(AgentStepResult.ToPerson(limit));

            default:
                // What the person or a control said is for whoever decides next: a reading of the code does not use it up.
                Remember(memory, pending, result, keepsNote: pending.ByCode && tool.Effect == AgentToolEffect.Read);
                // Its own action changed the case: looking at it again is not going round in circles.
                if (tool.Effect != AgentToolEffect.Read && result.Outcome == AgentStepOutcome.Ok)
                    memory.Reads.Clear();
                var ends = pending.Closing is not null && result.Outcome == AgentStepOutcome.Ok;
                return About(new AgentStepResult(ends ? AgentStepProgress.Completed : AgentStepProgress.Again, result.Outcome, result.ReasonCode)
                {
                    Output = ends ? AgentJson.ToElement(new { summary = pending.Closing }) : null,
                    Facts = facts,
                    Evidence = evidence,
                    Changed = result.Outcome != AgentStepOutcome.Rejected,
                });
        }
    }

    private static void Remember(AgentStepMemory memory, AgentPendingAction pending, AgentToolResult result, bool keepsNote = false)
    {
        var output = result.Output is { } value ? AgentResultSize.Fit(value, AgentStepPrompt.MaxResultLength) : (JsonElement?)null;
        if (keepsNote && memory.Note is { } note && memory.NotePlace?.Note != note)
            memory.NotePlace = new AgentNotePlace(note, memory.Turns.Count);
        memory.Turns.Add(new AgentTurn(
            pending.CallId, pending.Tool, pending.Arguments, AgentJson.ToElement(new { outcome = result.Outcome, reason = result.ReasonCode, output }), pending.ByCode));
        memory.Pending = null;
        if (!keepsNote)
            memory.Tell(null);
    }

    private sealed record Final(string Status, string Reason, string Summary, JsonElement? Output)
    {
        // The model writes placeholders: here they become names again, before anything is saved, shown or handed to the next step.
        public static Final? From(JsonElement json, AgentPromptShield shield)
        {
            if (json.ValueKind != JsonValueKind.Object || Text(json, "status") is not ("done" or "rejected" or "needsPerson"))
                return null;

            return new Final(
                Text(json, "status")!,
                Cut(shield.ForPeople(Text(json, "reason") ?? Text(json, "summary") ?? string.Empty), MaxReasonLength),
                Cut(shield.ForPeople(Text(json, "summary") ?? string.Empty), MaxSummaryLength),
                json.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Object ? shield.ForPeople(output) : null);
        }

        private static string? Text(JsonElement json, string name) => json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        public static string Cut(string text, int length) => text.Length <= length ? text : text[..length];
    }
}
