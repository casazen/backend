using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services.Portals;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Steps;

/// <summary>
/// One operation on a connected site: «portal/operation» in the target of the step. When the site wants a person the step waits for that person, and whoever signs in, from any
/// page, lets every flow that waits for the same site go on.
/// </summary>
public sealed class BrowserStepExecutor(IAgentToolRunner runner, IPortalCatalog catalog, PortalStore store, PortalWaits waits, IOptionsMonitor<PortalOptions> options) : IAgentStepExecutor
{
    public const string Enter = "enter";

    public const string Later = "later";

    public const string AccessInput = "portalAccess";

    public const string CodeInput = "portalCode";

    public const string PasswordInput = "portalPassword";

    // How often a flow that waits for the access asked by another one looks whether that one gave up.
    private static readonly TimeSpan SharedCheck = TimeSpan.FromHours(6);

    private static readonly TimeOnly Morning = new(9, 0);

    public AgentStepKind Kind => AgentStepKind.Browser;

    public async Task<AgentStepResult> ExecuteAsync(AgentStepContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var parts = (context.Step.Target ?? string.Empty).Split('/', 2);
        if (parts.Length != 2 || catalog.Find(parts[0]) is not { } card)
            return AgentStepResult.ToPerson(PortalReasons.PortalUnknown);
        if (card.Operation(parts[1]) is not { } operation)
            return AgentStepResult.ToPerson(PortalReasons.OperationUnknown);

        var tool = operation.Kind == PortalOperationKind.Submit ? PortalSubmitTool.Definition : PortalReadTool.Definition;
        var input = InputOf(context, card, operation);
        AgentStepResult About(AgentStepResult result) => result with { Tool = tool.Name, ToolVersion = tool.Version, Input = input };

        switch (context.Answer)
        {
            case { Kind: AgentWaitKind.Confirmation, Option: AgentAnswerOptions.Expired }:
                return About(AgentStepResult.ToPerson(AgentReasons.ConfirmExpired));
            case { Kind: AgentWaitKind.Confirmation, Option: AgentAnswerOptions.Reject }:
                return About(new AgentStepResult(AgentStepProgress.Rejected, AgentStepOutcome.Rejected, AgentReasons.ConfirmRejected));
            case { Kind: AgentWaitKind.PersonalAccess, Option: AgentAnswerOptions.Expired } expired:
                return About(AgentStepResult.ToPerson(expired.Code));
            case { Kind: AgentWaitKind.PersonalAccess, Option: Later } when Known(context.Memory) is { } known:
                return About(Postpone(context, known));
            // The code did not arrive by itself. The page still waits for it: signing in again would only send another one.
            case { Code: PortalReasons.CodeAwaited, Option: AgentAnswerOptions.Time } when Known(context.Memory) is { } known:
                return About(await AskAsync(context, known, PortalReasons.CodeNeeded, ct));
        }

        var result = await runner.RunAsync(
            tool.Name,
            new AgentToolCall(context.OrgId, context.UserId, context.RunId, context.IdempotencyKey, input, context.DryRun),
            context.Limits with { AllowedTools = [tool.Name] },
            ct);
        var facts = result.Confirmation?.Facts ?? new Dictionary<string, string>();
        if (context.DryRun)
        {
            return About(result.Outcome is AgentStepOutcome.Ok or AgentStepOutcome.NeedsConfirmation
                ? new AgentStepResult(AgentStepProgress.Completed, result.Outcome, PortalReasons.Simulated) { Facts = facts }
                : AgentStepResult.ToPerson(result.ReasonCode) with { Facts = facts });
        }

        return About(result.Outcome switch
        {
            AgentStepOutcome.Ok => AgentStepResult.Done(result.ReasonCode, result.Output) with { Facts = facts, Evidence = result.Evidence ?? [] },
            AgentStepOutcome.NeedsConfirmation => AgentStepResult.Suspend(AgentToolInput.ConfirmationWait(tool, input, result), AgentStepOutcome.NeedsConfirmation) with { Facts = facts },
            AgentStepOutcome.Rejected when result.ReasonCode == PortalReasons.SubmitRejected =>
                new AgentStepResult(AgentStepProgress.Rejected, AgentStepOutcome.Rejected, result.ReasonCode) { Facts = facts },
            AgentStepOutcome.Rejected => AgentStepResult.ToPerson(result.ReasonCode) with { Facts = facts },
            _ => await StoppedAsync(context, result, facts, ct),
        });
    }

    private async Task<AgentStepResult> StoppedAsync(AgentStepContext context, AgentToolResult result, IReadOnlyDictionary<string, string> facts, CancellationToken ct)
    {
        var code = result.ReasonCode;
        if (PortalReasons.IsTransient(code) || code is AgentReasons.ToolBusy or AgentReasons.ToolUnavailable)
            return AgentStepResult.Fail(code, transient: true) with { Facts = facts };

        var waitsForAccess = code == PortalReasons.CodeAwaited || PortalReasons.IsAccess(code) || PortalReasons.IsRefusal(code);
        if (!waitsForAccess || ConnectionOf(result) is not { } id)
            return AgentStepResult.ToPerson(code) with { Facts = facts };

        var asked = new Asked(id, facts);
        context.Memory.Note = AgentJson.Serialize(asked);
        if (code != PortalReasons.CodeAwaited)
            return await AskAsync(context, asked, code, ct);

        return AgentStepResult.Suspend(new AgentWaitRequest(AgentWaitKind.Event, code)
        {
            EventType = PortalWaits.EventType,
            EventEntityId = id,
            WakeAt = context.Now.AddMinutes(options.CurrentValue.CodeAwaitMinutes),
        }) with
        { Facts = facts };
    }

    private async Task<AgentStepResult> AskAsync(AgentStepContext context, Asked asked, string code, CancellationToken ct)
    {
        // One access is enough for everybody: only the first flow asks for it.
        if (await waits.IsAskedAsync(context.OrgId, asked.ConnectionId, context.RunId, ct))
        {
            return AgentStepResult.Suspend(new AgentWaitRequest(AgentWaitKind.Event, PortalReasons.AccessShared)
            {
                EventType = PortalWaits.EventType,
                EventEntityId = asked.ConnectionId,
                WakeAt = context.Now + SharedCheck,
            }) with
            { Facts = asked.Facts };
        }

        // The question rings for the owner of the flow. The access can be of somebody else.
        if (await store.FindAsync(context.OrgId, asked.ConnectionId, ct) is { HolderUserId: { } holder } && holder != context.UserId)
        {
            await store.RingAsync(
                context.OrgId, holder, PortalNotificationTypes.AccessNeeded, asked.ConnectionId,
                string.Create(CultureInfo.InvariantCulture, $"portal-asked:{asked.ConnectionId:N}:{context.RunId:N}:{context.Number}"), ct);
        }

        var kind = code == PortalReasons.CodeNeeded ? CodeInput : PortalReasons.IsRefusal(code) ? PasswordInput : AccessInput;
        return AgentStepResult.Suspend(
            new AgentWaitRequest(AgentWaitKind.PersonalAccess, code)
            {
                EventType = PortalWaits.EventType,
                EventEntityId = asked.ConnectionId,
                Question = new AgentQuestion(code, asked.Facts, [new AgentQuestionOption(Enter, Primary: true), new AgentQuestionOption(Later)])
                {
                    Input = new AgentQuestionInput(kind, AgentJson.ToElement(new { connectionId = asked.ConnectionId })),
                },
            },
            AgentStepOutcome.NeedsConfirmation) with
        { Facts = asked.Facts };
    }

    // Whoever signs in before then wakes it all the same.
    private static AgentStepResult Postpone(AgentStepContext context, Asked asked) =>
        AgentStepResult.Suspend(new AgentWaitRequest(AgentWaitKind.Time, PortalReasons.AccessPostponed)
        {
            EventType = PortalWaits.EventType,
            EventEntityId = asked.ConnectionId,
            WakeAt = RomeCalendar.ToUtc(RomeCalendar.DateInRome(context.Now).AddDays(1), Morning),
        }) with
        { Facts = asked.Facts };

    /// <summary>The case says the house; the previous steps named by «input» give the period and the values the operation asks for.</summary>
    private static JsonElement InputOf(AgentStepContext context, PortalCard card, PortalOperation operation)
    {
        string? period = null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var output in context.Step.Input.Where(context.Outputs.ContainsKey).Select(key => context.Outputs[key]))
        {
            foreach (var source in new[] { output, Inner(output) }.Where(source => source.ValueKind == JsonValueKind.Object))
            {
                foreach (var member in source.EnumerateObject())
                {
                    if (Text(member.Value) is not { } text)
                        continue;
                    if (member.Name == "period")
                        period = text;
                    else if (operation.Inputs.ContainsKey(member.Name))
                        values[member.Name] = text;
                }
            }
        }

        return AgentJson.ToElement(new
        {
            portal = card.Key,
            operation = operation.Key,
            period,
            propertyIds = context.Subject.PropertyId is { } house ? new[] { house } : null,
            values = values.Count > 0 ? values : null,
        });
    }

    // A specialist puts what it found under «output», next to its summary.
    private static JsonElement Inner(JsonElement output) =>
        output.ValueKind == JsonValueKind.Object && output.TryGetProperty("output", out var inner) ? inner : default;

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null,
    };

    private static Guid? ConnectionOf(AgentToolResult result) =>
        result.Output is { ValueKind: JsonValueKind.Object } output && output.TryGetProperty("connectionId", out var id) && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var known) ? known : null;

    private static Asked? Known(AgentStepMemory memory) => AgentJson.Read<Asked>(memory.Note);

    private sealed record Asked(Guid ConnectionId, IReadOnlyDictionary<string, string> Facts);
}
