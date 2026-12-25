using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Events;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Routines;

/// <summary>
/// What the routines did by themselves, read from their own log and shown like the runs of a flow. Nothing is copied. A routine works on every house, so this is for who
/// reaches all of them: the caller checks it.
/// </summary>
public sealed class AgentRoutineRuns(AppDbContext db, IAgentSubjects subjects, IFeatureFlags featureFlags)
{
    private const string SimulatedMark = $"\"{RoutineActionOutcomes.Simulated}\"";

    private static readonly string[] Open = [RoutineExecutionOutcomes.Pending, RoutineExecutionOutcomes.Running, RoutineExecutionOutcomes.Waiting];

    private bool Enabled => featureFlags.IsOn(FeatureFlags.AgentEngine) && featureFlags.IsEnabled(FeatureFlags.Routines);

    public async Task<IReadOnlyDictionary<Guid, AgentFlowStats>> StatsAsync(Guid orgId, DateTime since, CancellationToken ct)
    {
        if (!Enabled)
            return new Dictionary<Guid, AgentFlowStats>();

        var flows = await FlowsAsync(orgId, ct);
        var ids = flows.Keys.ToList();
        var rows = await OwnExecutions(orgId, ids)
            .Where(e => (e.CompletedAt >= since || Open.Contains(e.Outcome)) && !e.ResultJson.Contains(SimulatedMark))
            .GroupBy(e => e.RoutineId)
            .Select(group => new
            {
                RoutineId = group.Key,
                Done = group.Count(e => e.Outcome == RoutineExecutionOutcomes.Success),
                Failed = group.Count(e => e.Outcome == RoutineExecutionOutcomes.Failed),
                Open = group.Count(e => Open.Contains(e.Outcome)),
            })
            .ToListAsync(ct);
        return rows.GroupBy(row => flows[row.RoutineId].Flow.Id)
            .ToDictionary(group => group.Key, group => new AgentFlowStats(group.Sum(row => row.Done), group.Sum(row => row.Done + row.Failed), 0, group.Sum(row => row.Open)));
    }

    public async Task<int> CountSinceAsync(Guid orgId, DateTime since, CancellationToken ct)
    {
        if (!Enabled)
            return 0;

        var ids = (await FlowsAsync(orgId, ct)).Keys.ToList();
        return await OwnExecutions(orgId, ids).CountAsync(e => e.StartedAt >= since, ct);
    }

    public async Task<IReadOnlyList<AgentRunView>> ListAsync(Guid orgId, AgentRunFilter filter, int count, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        if (!Enabled || OutcomesOf(filter.Status) is not { } outcomes)
            return [];

        var flows = await FlowsAsync(orgId, ct);
        var ids = flows.Where(row => filter.FlowId == null || row.Value.Flow.Id == filter.FlowId).Select(row => row.Key).ToList();
        if (ids.Count == 0)
            return [];

        var executions = OwnExecutions(orgId, ids).Where(e => outcomes.Contains(e.Outcome));
        if (filter.SubjectId is { } subject)
        {
            var events = await EventsAboutAsync(orgId, subject, ct);
            executions = executions.Where(e => events.Contains(e.EventId));
        }

        var rows = await executions.OrderByDescending(e => e.StartedAt).ThenBy(e => e.Id).Take(count).ToListAsync(ct);
        return await ViewsAsync(orgId, rows, flows, ct);
    }

    public async Task<AgentRunView?> FindAsync(Guid orgId, Guid runId, CancellationToken ct)
    {
        if (!Enabled)
            return null;

        var flows = await FlowsAsync(orgId, ct);
        if (await OwnExecutions(orgId, [.. flows.Keys]).FirstOrDefaultAsync(e => e.Id == runId, ct) is not { } execution)
            return null;

        var routine = flows[execution.RoutineId].Routine;
        var definition = AgentRoutineFlows.DefinitionOf(routine) with { Triggers = [AgentRoutineStart.TriggerOf(routine)] };
        return (await ViewsAsync(orgId, [execution], flows, ct))[0] with
        {
            Detail = new AgentRunDetailView(definition, definition.Goal!.Text, StepsOf(execution), new Dictionary<string, bool?>()),
        };
    }

    /// <summary>A routine is not answered, stopped or resumed from here: it has nothing to be answered, and ends by itself.</summary>
    public async Task EnsureNotRoutineAsync(Guid orgId, Guid runId, CancellationToken ct)
    {
        if (Enabled && await OwnExecutions(orgId, [.. (await FlowsAsync(orgId, ct)).Keys]).AnyAsync(e => e.Id == runId, ct))
            throw new DomainConflictException("agent_run_belongs_to_routine", "AgentRunBelongsToRoutine");
    }

    private sealed record Linked(Routine Routine, AgentFlow Flow);

    private async Task<Dictionary<Guid, Linked>> FlowsAsync(Guid orgId, CancellationToken ct)
    {
        var routines = await db.Routines.AsNoTracking().Where(r => r.OrgId == orgId).ToListAsync(ct);
        var holders = routines.Select(r => r.AgentFlowId).OfType<Guid>().ToList();
        var flows = await db.AgentFlows.AsNoTracking().Where(f => f.OrgId == orgId && f.DeletedAt == null && (f.RoutineId != null || holders.Contains(f.Id))).ToListAsync(ct);
        return routines
            .Select(routine => (Routine: routine, Flow: flows.FirstOrDefault(flow => flow.RoutineId == routine.Id) ?? flows.FirstOrDefault(flow => flow.Id == routine.AgentFlowId)))
            .Where(row => row.Flow is not null)
            .ToDictionary(row => row.Routine.Id, row => new Linked(row.Routine, row.Flow!));
    }

    private IQueryable<RoutineExecution> OwnExecutions(Guid orgId, List<Guid> routineIds) =>
        db.RoutineExecutions.AsNoTracking().Where(e => e.OrgId == orgId && e.AgentRunId == null && routineIds.Contains(e.RoutineId));

    private static string[]? OutcomesOf(AgentRunStatus? status) => status switch
    {
        null => [.. Open, RoutineExecutionOutcomes.Success, RoutineExecutionOutcomes.Failed],
        AgentRunStatus.Running => [RoutineExecutionOutcomes.Pending, RoutineExecutionOutcomes.Running],
        AgentRunStatus.Waiting => [RoutineExecutionOutcomes.Waiting],
        AgentRunStatus.Done => [RoutineExecutionOutcomes.Success],
        AgentRunStatus.Failed => [RoutineExecutionOutcomes.Failed],
        _ => null,
    };

    private async Task<List<string>> EventsAboutAsync(Guid orgId, Guid subjectId, CancellationToken ct)
    {
        var text = subjectId.ToString("D");
        var ids = await db.OutboxEvents.AsNoTracking().Where(e => e.OrgId == orgId && (e.EntityId == subjectId || e.PayloadJson.Contains(text))).Select(e => e.Id).ToListAsync(ct);
        return ids.Select(id => id.ToString("D")).ToList();
    }

    private async Task<IReadOnlyList<AgentRunView>> ViewsAsync(Guid orgId, IReadOnlyList<RoutineExecution> executions, IReadOnlyDictionary<Guid, Linked> flows, CancellationToken ct)
    {
        var ids = executions.Select(e => Guid.TryParse(e.EventId, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToList();
        var cases = (await db.OutboxEvents.AsNoTracking().Where(e => e.OrgId == orgId && ids.Contains(e.Id)).Select(e => new { e.Id, e.EventType, e.EntityId, e.PayloadJson }).ToListAsync(ct))
            .Select(e => (e.Id, Facts: AgentEventFacts.Of(e.EventType, e.EntityId, e.PayloadJson)))
            .Where(row => row.Facts.Subject() is not null)
            .ToDictionary(row => row.Id.ToString("D"), row => row.Facts.Subject()! with { PropertyId = row.Facts.PropertyId, BookingId = row.Facts.BookingId }, StringComparer.Ordinal);
        var labels = await subjects.LabelsAsync(orgId, cases.Values.DistinctBy(subject => subject.Id).ToList(), ct);
        return executions.Select(execution =>
        {
            // The events are kept for some weeks only: after that the log still says what was done, not on what.
            var subject = cases.GetValueOrDefault(execution.EventId) ?? new AgentSubject(AgentSubjectTypes.Booking, Guid.Empty);
            var flow = flows[execution.RoutineId].Flow;
            return new AgentRunView(RunOf(execution, flow, subject), flow.Name, labels.GetValueOrDefault(subject.Id), null);
        }).ToList();
    }

    private static AgentRun RunOf(RoutineExecution execution, AgentFlow flow, AgentSubject subject)
    {
        var result = RoutineExecutionResult.Parse(execution.ResultJson);
        return new AgentRun
        {
            Id = execution.Id,
            OrgId = execution.OrgId,
            FlowId = flow.Id,
            FlowVersionNumber = flow.ActiveVersion,
            SubjectType = subject.Type,
            SubjectId = subject.Id,
            PropertyId = subject.PropertyId,
            BookingId = subject.BookingId,
            Status = execution.Outcome switch
            {
                RoutineExecutionOutcomes.Success => AgentRunStatus.Done,
                RoutineExecutionOutcomes.Failed => AgentRunStatus.Failed,
                RoutineExecutionOutcomes.Waiting => AgentRunStatus.Waiting,
                _ => AgentRunStatus.Running,
            },
            StatusCode = AgentRoutineResults.CodeOf(execution.Outcome, result),
            TriggerKind = AgentTriggerKind.Event,
            TriggerKey = execution.EventId,
            OwnerUserId = flow.OwnerUserId,
            StartedAt = execution.StartedAt,
            EndedAt = execution.CompletedAt,
            Deadline = execution.CompletedAt ?? execution.ResumeAt ?? execution.StartedAt,
            NextStepAt = execution.ResumeAt,
            StepsUsed = result.Actions.Count,
            DryRun = result.Actions.Any(action => action.Outcome == RoutineActionOutcomes.Simulated),
        };
    }

    private static IReadOnlyList<AgentStep> StepsOf(RoutineExecution execution)
    {
        var result = RoutineExecutionResult.Parse(execution.ResultJson);
        AgentStep Step(int number) => new()
        {
            // The same line has the same id at every read: the page follows it by that.
            Id = AgentIds.Of(execution.Id, $"step:{number}"),
            OrgId = execution.OrgId,
            RunId = execution.Id,
            Number = number,
            StepKey = AgentRoutineFlows.StepKey,
            Kind = AgentStepKind.Routine,
            StartedAt = execution.StartedAt,
            CompletedAt = execution.CompletedAt,
        };

        if (result.Actions.Count == 0)
        {
            var only = Step(1);
            only.Outcome = execution.Outcome switch
            {
                RoutineExecutionOutcomes.Success => AgentStepOutcome.Ok,
                RoutineExecutionOutcomes.Failed => AgentStepOutcome.Failed,
                _ => null,
            };
            only.ReasonCode = AgentRoutineResults.CodeOf(execution.Outcome, result);
            return [only];
        }

        return result.Actions.Select((action, index) =>
        {
            var step = Step(index + 1);
            step.Tool = AgentRoutineResults.ToolOf(action.Type);
            step.Outcome = AgentRoutineResults.OutcomeOf(action.Outcome);
            step.ReasonCode = AgentRoutineResults.CodeOf(action);
            return step;
        }).ToList();
    }
}
