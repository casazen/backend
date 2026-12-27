using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Services.Observability;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Steps;

/// <summary>A control that accepts or refuses the work of the steps before it. It never corrects anything itself.</summary>
public sealed class CheckStepExecutor(IAgentGoalCheckCatalog checks, IOptions<AgentEngineOptions> options) : IAgentStepExecutor
{
    public AgentStepKind Kind => AgentStepKind.Check;

    public async Task<AgentStepResult> ExecuteAsync(AgentStepContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var evidence = new List<AgentEvidence>();
        var answers = new Dictionary<string, string>(StringComparer.Ordinal);
        var shown = new Dictionary<string, string>(StringComparer.Ordinal);
        string? said = null;
        string? pending = null;
        string? refused = null;
        var wakeAt = context.Now.AddMinutes(options.Value.GoalRecheckMinutes);
        var tokens = 0;
        foreach (var code in context.Step.Input.Concat(context.Step.Skills).Distinct(StringComparer.Ordinal))
        {
            if (checks.Find(code) is not { } check)
                return AgentStepResult.ToPerson(AgentReasons.CheckUnknown) with { Facts = new Dictionary<string, string> { ["check"] = code } };

            using var span = AgentTelemetry.Start(AgentTelemetry.Check);
            var result = await check.EvaluateAsync(
                new AgentCheckContext(context.OrgId, context.Subject, context.UserId, context.Now, context.Deadline, context.DryRun, context.Step.Key, context.IdempotencyKey, context.Limits.MaxAmount, context.Limits.Currency, context.Limits.PropertyIds)
                {
                    IsTrial = context.DryRun && context.RunId is null,
                    WorkedOnAJob = context.WorkedOnAJob,
                },
                ct);
            span?.SetTag(AgentTelemetryNames.Check, code).SetTag(AgentTelemetryNames.Reason, result.ReasonCode);
            tokens += result.Tokens;
            evidence.AddRange(result.Evidence ?? []);
            answers[code] = shown[code] = result.Passed switch { true => "ok", false => "no", null => "wait" };
            foreach (var (name, value) in result.Facts ?? new Dictionary<string, string>())
                shown[name] = value;
            if (result.Passed == false)
                refused ??= result.ReasonCode;
            else if (result.Passed is null)
                pending ??= result.ReasonCode;
            else if (result.Facts is not null)
                said ??= result.ReasonCode;
            if (result.LookAgainAt is { } sooner && sooner > context.Now && sooner < wakeAt)
                wakeAt = sooner;
        }

        if (refused is not null)
        {
            return new AgentStepResult(AgentStepProgress.Rejected, AgentStepOutcome.Rejected, refused) { Evidence = evidence, Facts = shown, Tokens = tokens };
        }

        // In a trial nothing comes later: what cannot be told yet does not stop the case.
        if (pending is not null && !context.DryRun)
        {
            return AgentStepResult.Suspend(new AgentWaitRequest(AgentWaitKind.Event, pending)
            {
                WakeAt = wakeAt,
                Deadline = context.Deadline,
            }) with
            { Evidence = evidence, Facts = shown, Tokens = tokens };
        }

        return new AgentStepResult(AgentStepProgress.Completed, AgentStepOutcome.Ok, pending ?? said ?? AgentReasons.CheckPassed)
        {
            Output = AgentJson.ToElement(answers),
            Evidence = evidence,
            Facts = shown,
            Tokens = tokens,
        };
    }
}
