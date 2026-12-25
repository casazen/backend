using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Steps;

/// <summary>Sends what the steps before found to a service outside CasaZen, at an address an administrator confirmed.</summary>
public sealed class WebhookStepExecutor(
    AppDbContext db, AgentWebhookPayload payload, IAgentWebhookSender sender, IFeatureFlags featureFlags, IAgentCallLog? calls = null) : IAgentStepExecutor
{
    public static IReadOnlyList<TimeSpan> Pauses { get; } =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(6)];

    public AgentStepKind Kind => AgentStepKind.Webhook;

    public async Task<AgentStepResult> ExecuteAsync(AgentStepContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!featureFlags.IsOn(FeatureFlags.AgentWebhooks))
            return AgentStepResult.ToPerson(AgentWebhookReasons.Off);

        switch (context.Answer)
        {
            case { Kind: AgentWaitKind.Confirmation, Option: AgentAnswerOptions.Expired }:
                return AgentStepResult.ToPerson(AgentReasons.ConfirmExpired);
            case { Kind: AgentWaitKind.Confirmation, Option: not AgentAnswerOptions.Approve }:
                return new AgentStepResult(AgentStepProgress.Rejected, AgentStepOutcome.Rejected, AgentReasons.ConfirmRejected) { Changed = false };
        }

        var key = context.Step.Target ?? string.Empty;
        var target = await db.AgentWebhookTargets.AsNoTracking().FirstOrDefaultAsync(row => row.OrgId == context.OrgId && row.Key == key && row.RevokedAt == null, ct);
        var facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["host"] = target?.Host ?? key };
        if (target is not { Status: AgentWebhookTargetStatus.Confirmed })
            return NotConfirmed(context, target) with { Facts = facts };
        if (context.DryRun)
            return AgentStepResult.Done(AgentWebhookReasons.Simulated) with { Facts = facts, Outcome = await AsksAsync(context, ct) ? AgentStepOutcome.NeedsConfirmation : AgentStepOutcome.Ok };
        if (context.Memory.Deliveries == 0 && context.Answer is not { Kind: AgentWaitKind.Confirmation } && await AsksAsync(context, ct))
            return AgentStepResult.Suspend(QuestionOf(facts), AgentStepOutcome.NeedsConfirmation) with { Facts = facts };
        if (await IsOfTheDemoAsync(target, ct))
            return AgentStepResult.Done(AgentWebhookReasons.Simulated) with { Facts = facts };

        var id = IdOf(context.IdempotencyKey);
        var body = await payload.BuildAsync(context, id, target is { IncludesGuests: true, GuestsConfirmedAt: not null }, ct);
        if (body.Length > AgentWebhookPayload.MaxBytes)
            return AgentStepResult.Fail(AgentWebhookReasons.TooLarge) with { Facts = facts };

        var answer = await SendAsync(context, new AgentWebhookMessage(target.Url, target.Secret, id, body), ct);
        if (answer.Status is { } status)
            facts["status"] = status.ToString(CultureInfo.InvariantCulture);
        return answer.Outcome switch
        {
            AgentWebhookOutcome.Delivered => AgentStepResult.Done(AgentWebhookReasons.Sent, AgentJson.ToElement(new { delivered = true, status = answer.Status })) with { Facts = facts },
            AgentWebhookOutcome.Unreachable => TryLater(context, facts),
            AgentWebhookOutcome.Blocked => AgentStepResult.ToPerson(AgentWebhookReasons.AddressBlocked) with { Facts = facts },
            AgentWebhookOutcome.Redirected => AgentStepResult.ToPerson(AgentWebhookReasons.Redirected) with { Facts = facts },
            _ => AgentStepResult.Fail(AgentWebhookReasons.Refused) with { Facts = facts },
        };
    }

    // The address of the demo belongs to nobody: the run goes on to its end, and nothing leaves CasaZen.
    private Task<bool> IsOfTheDemoAsync(AgentWebhookTarget target, CancellationToken ct) =>
        db.TestDataMarkers.AnyAsync(
            marker => marker.OrgId == target.OrgId && marker.EntityType == TestDataEntities.AgentWebhookTarget && marker.EntityId == target.Id && marker.Origin == TestDataOrigins.Showcase, ct);

    private async Task<AgentWebhookAnswer> SendAsync(AgentStepContext context, AgentWebhookMessage message, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        using var span = AgentTelemetry.Start(AgentTelemetry.Webhook);
        var answer = await sender.SendAsync(message, ct);
        var (outcome, code) = answer.Outcome switch
        {
            AgentWebhookOutcome.Delivered => (AgentStepOutcome.Ok, AgentWebhookReasons.Sent),
            AgentWebhookOutcome.Unreachable => (AgentStepOutcome.Failed, AgentWebhookReasons.Unreachable),
            AgentWebhookOutcome.Blocked => (AgentStepOutcome.Failed, AgentWebhookReasons.AddressBlocked),
            AgentWebhookOutcome.Redirected => (AgentStepOutcome.Failed, AgentWebhookReasons.Redirected),
            _ => (AgentStepOutcome.Failed, AgentWebhookReasons.Refused),
        };
        AgentTelemetry.End(span, outcome, code);
        if (calls is not null)
            await calls.RecordAsync(new AgentCallRecord(context.OrgId, AgentCallKind.Webhook, outcome, code, Stopwatch.GetElapsedTime(started)) { RunId = context.RunId });
        return answer;
    }

    public static string IdOf(string idempotencyKey) => $"msg_{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(idempotencyKey)))[..32]}";

    private static AgentStepResult NotConfirmed(AgentStepContext context, AgentWebhookTarget? target) => context.DryRun
        ? new AgentStepResult(AgentStepProgress.Completed, AgentStepOutcome.NeedsConfirmation, AgentWebhookReasons.NotConfirmed)
        : AgentStepResult.ToPerson(target is null ? AgentWebhookReasons.TargetMissing : AgentWebhookReasons.NotConfirmed);

    private static AgentStepResult TryLater(AgentStepContext context, IReadOnlyDictionary<string, string> facts)
    {
        var sent = ++context.Memory.Deliveries;
        if (sent > Pauses.Count || context.Now + Pauses[sent - 1] is var next && next >= context.Deadline)
            return AgentStepResult.Fail(AgentWebhookReasons.Unreachable) with { Facts = facts };

        return AgentStepResult.Suspend(new AgentWaitRequest(AgentWaitKind.Time, AgentWebhookReasons.Retrying) { WakeAt = next }, AgentStepOutcome.Retried) with { Facts = facts };
    }

    // What leaves CasaZen cannot be taken back: a flow that asks before it acts asks here too, unless a person already said yes in a step before this one.
    private async Task<bool> AsksAsync(AgentStepContext context, CancellationToken ct)
    {
        if (context.Limits.Autonomy != AgentAutonomy.Ask)
            return false;

        var questions = Before(context.Definition, context.Step).Where(step => step.Kind == AgentStepKind.Confirm).Select(step => step.Key).ToList();
        if (questions.Count == 0)
            return true;

        return context.RunId is not { } runId
               || !await db.AgentSteps.AnyAsync(row => row.RunId == runId && questions.Contains(row.StepKey) && row.ReasonCode == AgentReasons.ConfirmApproved, ct);
    }

    private static List<AgentFlowStep> Before(AgentFlowDefinition definition, AgentFlowStep step)
    {
        var found = new Dictionary<string, AgentFlowStep>(StringComparer.Ordinal);
        var queue = new Queue<string>(step.After);
        while (queue.TryDequeue(out var key))
        {
            if (definition.Find(key) is not { } parent || !found.TryAdd(key, parent))
                continue;
            foreach (var next in parent.After)
                queue.Enqueue(next);
        }

        return [.. found.Values];
    }

    private static AgentWaitRequest QuestionOf(IReadOnlyDictionary<string, string> facts) => new(AgentWaitKind.Confirmation, AgentWebhookReasons.AskToSend)
    {
        Question = new AgentQuestion(
            AgentWebhookReasons.AskToSend, facts, [new AgentQuestionOption(AgentAnswerOptions.Approve, Primary: true), new AgentQuestionOption(AgentAnswerOptions.Reject)]),
    };
}
