using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Steps;

/// <summary>Runs the code of a step. The code reaches CasaZen only through the tools it declared, with the permissions, the confirmations and the keys of everybody else.</summary>
public sealed class ScriptStepExecutor(
    AppDbContext db,
    IAgentScriptService scripts,
    IAgentToolRunner runner,
    IAgentToolCatalog catalog,
    IFeatureFlags featureFlags,
    IOptions<AgentScriptOptions> options,
    ILogger<ScriptStepExecutor> logger,
    IAgentCallLog? calls = null) : IAgentStepExecutor
{
    private const string NothingToDo = "nothingToDo";

    public AgentStepKind Kind => AgentStepKind.Script;

    public async Task<AgentStepResult> ExecuteAsync(AgentStepContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!featureFlags.IsOn(FeatureFlags.AgentScripts))
            return AgentStepResult.ToPerson(AgentScriptReasons.Off);
        if (Refusal(context) is { } refused)
            return refused;

        var (script, problem) = await ScriptAsync(context, ct);
        if (script is null)
            return AgentStepResult.ToPerson(problem!);

        var kept = context.Memory.Script ??= new AgentScriptMemory { Now = context.Now, Deadline = context.Deadline, Case = context.Subject };
        var made = new ScriptCalls(kept, options.Value.MaxKeptReadBytes, context.SaveMemory);
        AgentToolResult? question = null;
        var limits = context.Limits with { AllowedTools = script.AllowedFunctions };
        var started = Stopwatch.GetTimestamp();
        using var span = AgentTelemetry.Start(AgentTelemetry.Script);
        var execution = await scripts.ExecuteAsync(
            new AgentScriptRequest(script.Code, script.AllowedFunctions, InputOf(context, kept), options.Value.ToLimits(), kept.Now, context.IdempotencyKey),
            async (call, token) =>
            {
                var result = await CallAsync(context, made, call, limits, token);
                if (context.Recorder is { } recorder && IsWrite(call.Tool, limits) && result.Outcome is AgentStepOutcome.Ok or AgentStepOutcome.NeedsConfirmation)
                    recorder.Add(new AgentTrialWrite(context.Subject.Id, context.Step.Key, call.Tool, call.Input, result.Confirmation));
                if (!context.DryRun || result.Outcome is not (AgentStepOutcome.Ok or AgentStepOutcome.NeedsConfirmation))
                    return result;

                // A trial asks nobody: the script goes on as if the answer were yes, and the case says that it would have asked. What was not done has no answer to read.
                if (result.Outcome == AgentStepOutcome.NeedsConfirmation)
                    question ??= result;
                return result with { Outcome = AgentStepOutcome.Ok, Output = result.Output ?? AgentJson.Empty };
            },
            ct);

        await RecordAsync(context, execution, Stopwatch.GetElapsedTime(started), span);

        context.Memory.Pending = null;
        var facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["calls"] = execution.Calls.Count.ToString(CultureInfo.InvariantCulture) };
        var evidence = execution.Calls.SelectMany(call => call.Result.Evidence ?? []).Distinct().ToList();
        if (execution.AwaitingConfirmation is { } waiting)
            return Ask(context, waiting, facts) with { Evidence = evidence };
        if (!execution.Result.Ok)
        {
            // What stopped it is the one read a new attempt has to do again.
            if (StoppedByLastCall(execution) is { } stopped)
                kept.Reads.Remove(stopped.Call.Key);
            return Failure(context, execution) with { Evidence = evidence };
        }

        context.Recorder?.Add(new AgentTrialRun(context.Subject.Id, context.Step.Key, execution.Result.Output));

        var done = AgentStepResult.Done(AgentScriptReasons.Ok, execution.Result.Output) with { Facts = facts, Evidence = evidence };
        if (FoundNothing(execution.Result.Output))
            done = done with { Outcome = AgentStepOutcome.Skipped, ReasonCode = AgentScriptReasons.NothingToDo };
        return question is null
            ? done
            : done with { Outcome = AgentStepOutcome.NeedsConfirmation, ReasonCode = question.ReasonCode, Facts = question.Confirmation?.Facts ?? facts };
    }

    private Task<AgentToolResult> CallAsync(AgentStepContext context, ScriptCalls made, AgentScriptCall call, AgentExecutionLimits limits, CancellationToken ct)
    {
        if (context.DryRun)
            return RunAsync();
        return IsWrite(call.Tool, limits) ? made.WriteAsync(RunAsync, ct) : made.ReadAsync(call.Key, RunAsync);

        Task<AgentToolResult> RunAsync() =>
            runner.RunAsync(call.Tool, new AgentToolCall(context.OrgId, context.UserId, context.RunId, KeyOf(context, call), call.Input, context.DryRun), limits, ct);
    }

    private async Task RecordAsync(AgentStepContext context, AgentScriptExecution execution, TimeSpan elapsed, Activity? span)
    {
        var outcome = execution switch
        {
            { AwaitingConfirmation: not null } => AgentStepOutcome.NeedsConfirmation,
            { Result.Ok: true } => AgentStepOutcome.Ok,
            _ => AgentStepOutcome.Failed,
        };
        AgentTelemetry.End(span, outcome, execution.Result.ReasonCode);
        span?.SetTag(AgentTelemetryNames.Calls, execution.Calls.Count);
        if (calls is not null && !context.DryRun)
            await calls.RecordAsync(new AgentCallRecord(context.OrgId, AgentCallKind.Script, outcome, execution.Result.ReasonCode, elapsed) { RunId = context.RunId });
    }

    // Without a way to say «not this time» every condition on the data of a case would need an agent: the steps after it look at how the script ended.
    private static bool FoundNothing(JsonElement? output) =>
        output is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(NothingToDo, out var nothing) && nothing.ValueKind == JsonValueKind.True;

    // A script cannot change its mind: a no, or a yes to less than it asked, leaves the case to the flow or to the person.
    private static AgentStepResult? Refusal(AgentStepContext context) => context.Answer switch
    {
        { Kind: AgentWaitKind.Confirmation, Option: AgentAnswerOptions.Expired } => AgentStepResult.ToPerson(AgentReasons.ConfirmExpired),
        { Kind: AgentWaitKind.Confirmation, Option: AgentAnswerOptions.Reject } => new AgentStepResult(AgentStepProgress.Rejected, AgentStepOutcome.Rejected, AgentReasons.ConfirmRejected) { Changed = false },
        { Kind: AgentWaitKind.Confirmation, Option: AgentAnswerOptions.Approve, Value: { ValueKind: JsonValueKind.Number } value }
            when context.Memory.Pending?.AskedAmount is { } asked && value.GetDecimal() is var most && most < asked =>
            AgentStepResult.ToPerson(AgentReasons.LimitedByPerson) with
            {
                Facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["amount"] = AgentAmounts.Format(most, context.Limits.Currency) },
            },
        _ => null,
    };

    private async Task<(AgentScriptDraft? Script, string? Problem)> ScriptAsync(AgentStepContext context, CancellationToken ct)
    {
        if (context is { DryRun: true, Script: { } draft })
            return (draft, null);

        var saved = await db.AgentScripts.AsNoTracking()
            .FirstOrDefaultAsync(script => script.OrgId == context.OrgId && script.FlowVersionId == context.FlowVersionId && script.StepKey == context.Step.Key, ct);
        if (saved is null)
            return (null, AgentScriptReasons.Missing);

        if (!string.Equals(saved.Hash, HashOf(saved.Code), StringComparison.Ordinal))
        {
            logger.LogError("The script {ScriptId} of flow {FlowId} in org {OrgId} is not the one that was saved: it does not run", saved.Id, context.FlowId, context.OrgId);
            return (null, AgentScriptReasons.Altered);
        }

        return (new AgentScriptDraft(saved.StepKey, saved.Code, saved.Explanation, saved.AllowedFunctions), null);
    }

    public static string HashOf(string code) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    // Neither part changes while the step waits: a script that starts again with the same dates and the same answers finds what it already did instead of doing it twice.
    private static string KeyOf(AgentStepContext context, AgentScriptCall call)
    {
        var key = $"{context.IdempotencyKey}:{call.Key}";
        return key.Length <= AgentToolExecution.KeyMaxLength ? key : $"script:{HashOf(key)}";
    }

    private static JsonElement InputOf(AgentStepContext context, AgentScriptMemory kept)
    {
        var wanted = context.Step.Input;
        return AgentJson.ToElement(new
        {
            @case = new { type = kept.Case.Type, id = kept.Case.Id, propertyId = kept.Case.PropertyId, bookingId = kept.Case.BookingId },
            now = kept.Now,
            deadline = kept.Deadline,
            steps = context.Outputs.Where(output => wanted.Count == 0 || wanted.Contains(output.Key)).ToDictionary(output => output.Key, output => output.Value),
        });
    }

    private AgentStepResult Ask(AgentStepContext context, AgentScriptCallRecord waiting, IReadOnlyDictionary<string, string> facts)
    {
        var (call, result) = waiting;
        if (catalog.Find(call.Tool, context.Limits.VersionOf(call.Tool))?.Descriptor is not { } tool)
            return AgentStepResult.ToPerson(AgentReasons.ToolUnknown) with { Tool = call.Tool };

        context.Memory.Pending = new AgentPendingAction(call.Key, call.Tool, call.Input, result.Confirmation?.Amount);
        return AgentStepResult.Suspend(AgentToolInput.ConfirmationWait(tool, call.Input, result), AgentStepOutcome.NeedsConfirmation) with
        {
            Tool = tool.Name,
            ToolVersion = tool.Version,
            Input = call.Input,
            Facts = result.Confirmation?.Facts ?? facts,
        };
    }

    private static AgentScriptCallRecord? StoppedByLastCall(AgentScriptExecution execution) =>
        execution.Result.ReasonCode is AgentScriptReasons.ToolRejected or AgentScriptReasons.ToolFailed ? execution.Calls.LastOrDefault() : null;

    private bool IsWrite(string tool, AgentExecutionLimits limits) => catalog.Find(tool, limits.VersionOf(tool)) is { Descriptor.Effect: not AgentToolEffect.Read };

    private AgentStepResult Failure(AgentStepContext context, AgentScriptExecution execution)
    {
        var code = execution.Result.ReasonCode;
        logger.LogWarning(
            "The script of step {StepKey} of flow {FlowId}, run {RunId} of org {OrgId} stopped: {ReasonCode} after {Calls} calls and {Duration} ms",
            context.Step.Key, context.FlowId, context.RunId, context.OrgId, code, execution.Calls.Count, execution.Result.DurationMs);

        // What stopped the script says more than the script that stopped.
        if (StoppedByLastCall(execution) is { } last)
        {
            var about = last.Result.ReasonCode switch
            {
                AgentReasons.ToolForbidden or AgentReasons.ToolModuleMissing or AgentReasons.ToolDisabled => AgentStepResult.ToPerson(last.Result.ReasonCode),
                AgentReasons.ToolBusy or AgentReasons.ToolUnavailable => AgentStepResult.Fail(last.Result.ReasonCode, transient: true),
                _ => AgentStepResult.Fail(last.Result.ReasonCode),
            };
            return about with { Tool = last.Call.Tool, ToolVersion = catalog.Find(last.Call.Tool, context.Limits.VersionOf(last.Call.Tool))?.Descriptor.Version, Input = last.Call.Input };
        }

        return AgentStepResult.Fail(code, transient: code is AgentScriptReasons.Busy or AgentScriptReasons.ToolTimeout or AgentScriptReasons.Terminated) with { StoppedAt = execution.Result.StoppedAt };
    }
}
