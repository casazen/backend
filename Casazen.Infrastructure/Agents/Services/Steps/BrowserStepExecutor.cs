using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Portals;
using Casazen.Infrastructure.Agents.Services.Portals;

namespace Casazen.Infrastructure.Agents.Services.Steps;

/// <summary>One operation on a connected site: «portal/operation» in the target of the step.</summary>
public sealed class BrowserStepExecutor(IAgentToolRunner runner, IPortalCatalog catalog, PortalAccessWait access) : IAgentStepExecutor
{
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
        }

        if (AgentJson.Read<PortalAsked>(context.Memory.Note) is { } asked && await access.AfterAsync(context, asked, ct) is { } waiting)
            return About(waiting);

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

        if (!PortalAccessWait.IsNeededFor(code) || ConnectionOf(result) is not { } id)
            return AgentStepResult.ToPerson(code) with { Facts = facts };

        var asked = new PortalAsked(id, facts);
        context.Memory.Note = AgentJson.Serialize(asked);
        return await access.OpenAsync(context, asked, code, ct);
    }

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
}
