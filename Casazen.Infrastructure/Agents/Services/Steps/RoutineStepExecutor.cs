using System.Globalization;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Routines.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Events;
using Casazen.Infrastructure.Agents.Services.Routines;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Steps;

/// <summary>
/// Runs a routine as a step, with its own condition, actions and guards. The routine keeps its own log and its own waits: here the step only looks at how it ended.
/// </summary>
public sealed class RoutineStepExecutor(AppDbContext db, IRoutineService engine, IAgentAccess access, IFeatureFlags featureFlags) : IAgentStepExecutor
{
    private static readonly TimeSpan LookAgain = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RunningTooLong = TimeSpan.FromMinutes(15);

    // The engine of the routines looks for its late waits by itself: this is how long that can take before somebody has to know.
    private static readonly TimeSpan WaitingTooLong = TimeSpan.FromHours(6);

    public AgentStepKind Kind => AgentStepKind.Routine;

    public async Task<AgentStepResult> ExecuteAsync(AgentStepContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!featureFlags.IsEnabled(FeatureFlags.Routines))
            return AgentStepResult.ToPerson(AgentRoutineReasons.Off);
        if (AgentRoutineStart.IdOf(context.Step) is not { } id || await db.Routines.AsNoTracking().FirstOrDefaultAsync(r => r.OrgId == context.OrgId && r.Id == id, ct) is not { } routine)
            return AgentStepResult.ToPerson(AgentRoutineReasons.Missing);
        if (!await access.CanAsync(context.OrgId, context.UserId, AgentRoutineLinks.RoutinePermission, context.Subject.PropertyId, ct)
            || (AgentRoutineLinks.MovesMoney(routine) && !await access.CanAsync(context.OrgId, context.UserId, AgentRoutineLinks.PaymentPermission, context.Subject.PropertyId, ct)))
            return AgentStepResult.ToPerson(AgentRoutineReasons.OwnerNoPermission);

        var (key, payload) = await EventAsync(context, routine, ct);
        if (context.DryRun || context.RunId is not { } runId)
            return Told(await engine.SimulateAsync(context.OrgId, id, payload, ct));

        return await engine.RunForAgentAsync(new RoutineAgentCall(context.OrgId, id, key, payload, runId), ct) is { } execution
            ? Told(execution, context.Now)
            : Skipped(AgentRoutineReasons.ConditionNotMet);
    }

    // The first step on a routine takes the event that started the flow, with the key the routine uses by itself: whichever of the two comes first, the other finds it done.
    private async Task<(string Key, Dictionary<string, object?> Payload)> EventAsync(AgentStepContext context, Routine routine, CancellationToken ct)
    {
        var trigger = context.RunId is { } runId ? await db.AgentRuns.AsNoTracking().Where(run => run.Id == runId).Select(run => run.TriggerKey).FirstOrDefaultAsync(ct) : null;
        var first = context.Definition.Steps.First(step => step.Kind == AgentStepKind.Routine && AgentRoutineStart.IdOf(step) == routine.Id).Key == context.Step.Key;
        var payload = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var key = $"run:{context.RunId:N}:{context.Step.Key}";
        if (trigger is not null && AgentEventAncestry.EventOf(trigger) is { } eventId)
        {
            if (first)
                key = eventId.ToString("D");
            if (await db.OutboxEvents.AsNoTracking().Where(e => e.OrgId == context.OrgId && e.Id == eventId).Select(e => new { e.EventType, e.PayloadJson }).FirstOrDefaultAsync(ct) is { } known)
            {
                foreach (var (name, value) in RoutinePayload.FromJson(known.PayloadJson))
                    payload[name] = value;
                payload["EventType"] = known.EventType.ToString();
            }
        }

        // The case of the run is what the flow works on, also when the event did not name it.
        payload.TryAdd("EventType", routine.EventType.ToString());
        if (context.Subject.BookingId is { } booking)
            payload["bookingId"] = booking;
        if (context.Subject.PropertyId is { } property)
            payload["propertyId"] = property;
        return (key, payload);
    }

    private static AgentStepResult Told(RoutineExecution execution, DateTime now)
    {
        var result = RoutineExecutionResult.Parse(execution.ResultJson);
        var code = AgentRoutineResults.CodeOf(execution.Outcome, result);
        var told = execution.Outcome switch
        {
            RoutineExecutionOutcomes.Success when result.Actions.Any(AgentRoutineResults.DidIt) => AgentStepResult.Done(code),
            RoutineExecutionOutcomes.Success => Skipped(code),
            RoutineExecutionOutcomes.Failed => AgentStepResult.Fail(code),
            RoutineExecutionOutcomes.Waiting when execution.ResumeAt is { } resumeAt => resumeAt + WaitingTooLong < now ? AgentStepResult.ToPerson(AgentRoutineReasons.Stuck) : Later(code, resumeAt, now),
            _ => execution.StartedAt + RunningTooLong < now ? AgentStepResult.ToPerson(AgentRoutineReasons.Stuck) : Later(code, now, now),
        };
        return told with
        {
            Output = AgentJson.ToElement(new
            {
                outcome = AgentJsonNames.Camel(execution.Outcome),
                actions = result.Actions.Select(action => new { type = AgentJsonNames.Camel(action.Type.ToString()), outcome = action.Outcome, code = action.Code }).ToList(),
            }),
        };
    }

    private static AgentStepResult Told(RoutineSimulationResult simulation)
    {
        if (simulation.Code is { } wrong)
            return AgentStepResult.Fail(AgentRoutineReasons.OfRoutine(wrong));
        if (!simulation.ConditionsMatched)
            return Skipped(AgentRoutineReasons.ConditionNotMet);

        var would = simulation.Actions.Count(action => !action.WouldBlock);
        return would switch
        {
            0 => Skipped(simulation.Actions.FirstOrDefault(action => action.Code is not null)?.Code is { } code ? AgentRoutineReasons.OfRoutine(code) : AgentRoutineReasons.NothingToDo),
            1 => AgentStepResult.Done(AgentRoutineReasons.WouldDo),
            _ => AgentStepResult.Done(AgentRoutineReasons.WouldDoMore) with { Facts = new Dictionary<string, string> { ["count"] = would.ToString(CultureInfo.InvariantCulture) } },
        };
    }

    private static AgentStepResult Skipped(string code) => new(AgentStepProgress.Completed, AgentStepOutcome.Skipped, code);

    private static AgentStepResult Later(string code, DateTime from, DateTime now) =>
        AgentStepResult.Suspend(new AgentWaitRequest(AgentWaitKind.Time, code) { WakeAt = (from > now ? from : now) + LookAgain });
}
