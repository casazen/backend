using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Authorization;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services.Builtins;
using Casazen.Infrastructure.Agents.Services.Routines;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentRunService(
    AppDbContext db,
    IAgentAccess access,
    IAgentReachReader reaches,
    IAgentSubjects subjects,
    IAgentRunStarter starter,
    IAgentQuestions questions,
    AgentRunCloser closer,
    IAgentGoalCheckCatalog checks,
    IAgentRealtimePublisher realtime,
    IAgentRoutineFlows routineFlows,
    AgentRoutineRuns routineRuns,
    AgentBuiltins builtins,
    IAgentMemory memories,
    IAutomationSuggestions automations,
    IFeatureFlags featureFlags,
    IOptions<AgentEngineOptions> options,
    TimeProvider clock) : IAgentRunService
{
    public const int MaxRuns = 100;
    public const int MaxOpenQuestions = 50;

    public async Task<AgentOverview> OverviewAsync(Guid orgId, string userId, CancellationToken ct)
    {
        var reach = await ReachOrThrowAsync(orgId, userId, HostPermissions.AgentsRead, ct);
        await routineFlows.EnsureAsync(orgId, ct);
        var withRoutines = featureFlags.IsEnabled(FeatureFlags.Routines);
        var flows = await db.AgentFlows.AsNoTracking()
            .Where(flow => flow.OrgId == orgId && flow.DeletedAt == null && flow.BuiltinKey == null
                           && (withRoutines || flow.RoutineId == null || db.Routines.Any(routine => routine.OrgId == orgId && routine.AgentFlowId == flow.Id)))
            .ToListAsync(ct);
        var ofCasaZen = await builtins.ListAsync(orgId, userId, reach, ct);
        var asking = await VisibleAsync(orgId, userId, reach, db.AgentRuns.AsNoTracking().Where(run => run.Status == AgentRunStatus.WaitingPerson).OrderBy(run => run.Deadline), MaxOpenQuestions, ct);
        var today = RomeCalendar.StartOfDayUtc(DateOnly.FromDateTime(RomeCalendar.TodayAt(clock.GetUtcNow())));
        var runsToday = await Visible(orgId, reach, db.AgentRuns.AsNoTracking().Where(run => run.StartedAt >= today)).CountAsync(ct)
                        + (reach.PropertyIds is null ? await routineRuns.CountSinceAsync(orgId, today, ct) : 0);

        // The areas that are off say zero: what waits in them cannot be opened.
        var memory = featureFlags.IsOn(FeatureFlags.AgentMemory)
            ? (await memories.ListAsync(orgId, userId, new AgentMemoryFilter(AgentMemoryStatus.Proposed), ct)).Count
            : 0;
        var suggestions = featureFlags.IsOn(FeatureFlags.AutomationSuggestions)
            ? (await automations.ListAsync(orgId, userId, ct)).Count(suggestion => suggestion.Status == AutomationSuggestionStatus.Proposed)
            : 0;
        return new AgentOverview(asking, flows.Count(flow => AgentFlowRules.CanSee(flow, userId, reach)) + ofCasaZen.Count, runsToday, memory, suggestions);
    }

    public async Task<IReadOnlyList<AgentRunView>> ListAsync(Guid orgId, string userId, AgentRunFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var reach = await ReachOrThrowAsync(orgId, userId, HostPermissions.AgentsRead, ct);
        await routineFlows.EnsureAsync(orgId, ct);
        var runs = db.AgentRuns.AsNoTracking()
            .Where(run => (filter.FlowId == null || run.FlowId == filter.FlowId) && (filter.Status == null || run.Status == filter.Status)
                          && (filter.SubjectId == null || run.SubjectId == filter.SubjectId || run.BookingId == filter.SubjectId || run.PropertyId == filter.SubjectId))
            .OrderByDescending(run => run.StartedAt).ThenBy(run => run.Id);
        var views = await VisibleAsync(orgId, userId, reach, runs, MaxRuns, ct);
        return reach.PropertyIds is null
            ? views.Concat(await routineRuns.ListAsync(orgId, filter, MaxRuns, ct)).OrderByDescending(view => view.Run.StartedAt).ThenBy(view => view.Run.Id).Take(MaxRuns).ToList()
            : views;
    }

    public async Task<AgentRunView> GetAsync(Guid orgId, string userId, Guid runId, CancellationToken ct)
    {
        if (!await db.AgentRuns.AsNoTracking().AnyAsync(known => known.OrgId == orgId && known.Id == runId, ct)
            && (await ReachOrThrowAsync(orgId, userId, HostPermissions.AgentsRead, ct)).PropertyIds is null
            && await routineRuns.FindAsync(orgId, runId, ct) is { } byRoutine)
            return byRoutine;

        var (run, flow, reach) = await FindAsync(orgId, userId, runId, HostPermissions.AgentsRead, ct);
        var view = (await ViewsAsync(orgId, userId, [run], new Dictionary<Guid, AgentFlow> { [flow.Id] = flow }, ct))[0];
        var version = await db.AgentFlowVersions.AsNoTracking().FirstAsync(v => v.Id == run.FlowVersionId, ct);
        var definition = AgentFlowDefinition.FromStored(version.DefinitionJson) ?? new AgentFlowDefinition { Schema = 0 };
        var steps = await db.AgentSteps.AsNoTracking().Where(step => step.RunId == run.Id).OrderBy(step => step.Number).ToListAsync(ct);
        var canWrite = await access.CanAsync(orgId, userId, HostPermissions.AgentsWrite, null, ct);
        return view with
        {
            Detail = new AgentRunDetailView(definition, version.Goal, steps, await ChecksAsync(run, definition, ct))
            {
                CanResume = canWrite && await RefusalToResumeAsync(run, flow, userId, reach, ct) is null,
                CanCancel = canWrite && run.IsActive,
            },
        };
    }

    public async Task<AgentRunView> StartAsync(Guid orgId, string userId, Guid flowId, string subjectType, Guid subjectId, CancellationToken ct)
    {
        var reach = await ReachOrThrowAsync(orgId, userId, HostPermissions.AgentsWrite, ct);
        var flow = await db.AgentFlows.AsNoTracking().FirstOrDefaultAsync(f => f.OrgId == orgId && f.Id == flowId && f.DeletedAt == null, ct);
        if (flow is null || !AgentFlowRules.CanSee(flow, userId, reach))
            throw AgentErrors.FlowNotFound();
        if (flow.Status != AgentFlowStatus.Active)
            throw new DomainConflictException("agent_flow_not_active", "AgentFlowNotActive");

        var subject = await subjects.ReadAsync(orgId, subjectType, subjectId, ct);
        if (subject is null || !reach.Reaches(subject.Subject.PropertyId))
            throw new NotFoundException("The case of the run was not found or is not within reach") { Code = "agent_subject_not_found", MessageKey = "AgentSubjectNotFound" };

        // The run works with the permissions of the owner of the flow: who starts it by hand needs to be able to write on that case too.
        if (!await access.CanAsync(orgId, userId, HostPermissions.AgentsWrite, subject.Subject.PropertyId, ct))
            throw AgentErrors.NoAccess();

        var start = await starter.StartAsync(new AgentRunRequest(orgId, flowId, subject.Subject, AgentTriggerKind.Request, $"request:{Guid.NewGuid():N}"), ct);
        return start switch
        {
            { Outcome: AgentRunStartOutcome.Started, Run: { } run } => await GetAsync(orgId, userId, run.Id, ct),
            { Outcome: AgentRunStartOutcome.AlreadyActive or AgentRunStartOutcome.AlreadyStarted, Run: { } run } => throw new DomainConflictException("agent_run_already_active", "AgentRunAlreadyActive")
            {
                Extensions = new Dictionary<string, object?> { ["runId"] = run.Id },
            },
            _ => throw new DomainConflictException("agent_flow_cannot_start", "AgentFlowCannotStart"),
        };
    }

    public async Task<AgentRunView> AnswerAsync(Guid orgId, string userId, Guid runId, Guid waitId, string option, JsonElement? value, string? reason, CancellationToken ct)
    {
        var why = option == AgentAnswerOptions.Reject ? ApprovalQueueRules.NormalizeRejectionReason(reason) : null;
        await FindAsync(orgId, userId, runId, HostPermissions.AgentsWrite, ct);
        if (!await db.AgentWaits.AsNoTracking().AnyAsync(wait => wait.OrgId == orgId && wait.Id == waitId && wait.RunId == runId, ct))
            throw QuestionNotFound();

        switch (await questions.AnswerAsync(orgId, waitId, userId, option, value, ct))
        {
            case AgentAnswerResult.Answered:
                await questions.WithdrawAsync(orgId, waitId, why, ct);
                return await GetAsync(orgId, userId, runId, ct);
            case AgentAnswerResult.AlreadyAnswered:
                throw new DomainConflictException("agent_question_already_answered", "AgentQuestionAlreadyAnswered");
            case AgentAnswerResult.NotAllowed:
                throw new DomainForbiddenException("agent_answer_not_allowed", "AgentAnswerNotAllowed");
            case AgentAnswerResult.InvalidOption:
                throw new DomainRuleException("agent_answer_invalid", "AgentAnswerInvalid");
            default:
                throw QuestionNotFound();
        }
    }

    public Task<AgentRunView> TakeOverAsync(Guid orgId, string userId, Guid runId, CancellationToken ct) =>
        EndAsync(orgId, userId, runId, AgentRunStatus.HandedOver, AgentReasons.TakenOver, userId, ct);

    public Task<AgentRunView> CancelAsync(Guid orgId, string userId, Guid runId, CancellationToken ct) =>
        EndAsync(orgId, userId, runId, AgentRunStatus.Cancelled, AgentReasons.CancelledByPerson, null, ct);

    public async Task<AgentRunView> ResumeAsync(Guid orgId, string userId, Guid runId, CancellationToken ct)
    {
        var (_, flow, reach) = await FindAsync(orgId, userId, runId, HostPermissions.AgentsWrite, ct);
        var run = await db.AgentRuns.FirstAsync(r => r.Id == runId, ct);
        if (await RefusalToResumeAsync(run, flow, userId, reach, ct) is { } refusal)
            throw refusal;

        var now = clock.GetUtcNow().UtcDateTime;
        var state = AgentJson.Read<AgentRunState>(run.StateJson) ?? new AgentRunState();

        // The person looked at it and wants it to go on: the limits start again from here, the totals and the history do not.
        state.StepsBefore = run.StepsUsed;
        state.TokensBefore = run.TokensUsed;
        state.DecisionsBefore = run.AiDecisions;
        foreach (var step in state.Steps.Values.Where(step => step.State is AgentStepState.Active or AgentStepState.Failed))
        {
            step.State = AgentStepState.Pending;
            step.Outcome = null;
            step.Retries = 0;
            step.Revisions = 0;
            step.Memory.InvalidAnswers = 0;
            step.Memory.Reads.Clear();
            // Nothing left yet: the script looks at the case as it is now. Once it did something it has to go on from what it had read.
            if (step.Memory.Script is { Wrote: false })
                step.Memory.Script = null;
        }

        if (run.Deadline <= now)
            run.Deadline = now.AddHours(options.Value.QuestionHours);
        run.Status = AgentRunStatus.Running;
        run.StatusCode = AgentReasons.Resumed;
        run.TakenOverByUserId = null;
        run.WithPerson = true;
        run.EndedAt = null;
        run.IdleSteps = 0;
        run.NextStepAt = now;
        run.StateJson = AgentJson.Serialize(state);
        await db.SaveChangesAsync(ct);
        await starter.ScheduleAsync(orgId, runId, ct);
        await realtime.RunChangedAsync(orgId, runId, run.FlowId, run.PropertyId, run.Status, ct);
        return await GetAsync(orgId, userId, runId, ct);
    }

    private async Task<Exception?> RefusalToResumeAsync(AgentRun run, AgentFlow flow, string userId, AgentReach reach, CancellationToken ct)
    {
        if (!AgentFlowRules.CanEdit(flow, userId, reach))
            return AgentErrors.NotYours();
        if (run.Status is not (AgentRunStatus.HandedOver or AgentRunStatus.Failed))
            return new DomainConflictException("agent_run_not_resumable", "AgentRunNotResumable");
        if (flow is not { Status: AgentFlowStatus.Active, DeletedAt: null })
            return new DomainConflictException("agent_flow_not_active", "AgentFlowNotActive");

        return await db.AgentRuns.AnyAsync(r => r.FlowId == run.FlowId && r.Id != run.Id && r.SubjectType == run.SubjectType && r.SubjectId == run.SubjectId
                                                && (r.Status == AgentRunStatus.Running || r.Status == AgentRunStatus.Waiting || r.Status == AgentRunStatus.WaitingPerson), ct)
            ? new DomainConflictException("agent_run_already_active", "AgentRunAlreadyActive")
            : null;
    }

    private async Task<AgentRunView> EndAsync(Guid orgId, string userId, Guid runId, AgentRunStatus status, string code, string? takenOverBy, CancellationToken ct)
    {
        await FindAsync(orgId, userId, runId, HostPermissions.AgentsWrite, ct);
        if (!await closer.CloseAsync(orgId, runId, status, code, takenOverBy, ct))
            throw new DomainConflictException("agent_run_already_ended", "AgentRunAlreadyEnded");
        return await GetAsync(orgId, userId, runId, ct);
    }

    private async Task<(AgentRun Run, AgentFlow Flow, AgentReach Reach)> FindAsync(Guid orgId, string userId, Guid runId, string permission, CancellationToken ct)
    {
        var reach = await ReachOrThrowAsync(orgId, userId, permission, ct);
        var run = await db.AgentRuns.AsNoTracking().FirstOrDefaultAsync(r => r.OrgId == orgId && r.Id == runId, ct);
        if (run is null && permission == HostPermissions.AgentsWrite && reach.PropertyIds is null)
            await routineRuns.EnsureNotRoutineAsync(orgId, runId, ct);

        var flow = run is null ? null : await db.AgentFlows.AsNoTracking().FirstOrDefaultAsync(f => f.OrgId == orgId && f.Id == run.FlowId, ct);
        return run is not null && flow is not null && AgentFlowRules.CanSee(run, flow, userId, reach) ? (run, flow, reach) : throw AgentErrors.RunNotFound();
    }

    private async Task<AgentReach> ReachOrThrowAsync(Guid orgId, string userId, string permission, CancellationToken ct) =>
        await access.CanAsync(orgId, userId, permission, null, ct) && await reaches.ReachAsync(orgId, userId, ct) is { } reach ? reach : throw AgentErrors.NoAccess();

    // A run on a house is for who reaches the house. One on the whole organization is told apart by its flow, in memory.
    private static IQueryable<AgentRun> Visible(Guid orgId, AgentReach reach, IQueryable<AgentRun> runs)
    {
        var houses = reach.PropertyIds?.ToList();
        return runs.Where(run => run.OrgId == orgId && (houses == null || run.PropertyId == null || houses.Contains(run.PropertyId.Value)));
    }

    private async Task<IReadOnlyList<AgentRunView>> VisibleAsync(Guid orgId, string userId, AgentReach reach, IQueryable<AgentRun> query, int count, CancellationToken ct)
    {
        var runs = await Visible(orgId, reach, query).Take(count).ToListAsync(ct);
        var flowIds = runs.Select(run => run.FlowId).Distinct().ToList();
        var flows = await db.AgentFlows.AsNoTracking().Where(flow => flow.OrgId == orgId && flowIds.Contains(flow.Id)).ToDictionaryAsync(flow => flow.Id, ct);
        return await ViewsAsync(orgId, userId, runs.Where(run => AgentFlowRules.CanSee(run, flows[run.FlowId], userId, reach)).ToList(), flows, ct);
    }

    private async Task<IReadOnlyList<AgentRunView>> ViewsAsync(
        Guid orgId, string userId, IReadOnlyList<AgentRun> runs, IReadOnlyDictionary<Guid, AgentFlow> flows, CancellationToken ct)
    {
        var ids = runs.Select(run => run.Id).ToList();
        var waits = await db.AgentWaits.AsNoTracking().Where(wait => wait.OrgId == orgId && ids.Contains(wait.RunId) && wait.ResolvedAt == null).ToDictionaryAsync(wait => wait.RunId, ct);
        var labels = await subjects.LabelsAsync(orgId, runs.Select(run => new AgentSubject(run.SubjectType, run.SubjectId, run.PropertyId, run.BookingId)).DistinctBy(subject => subject.Id).ToList(), ct);
        var names = await AgentPeople.NamesAsync(db, runs.Select(run => run.TakenOverByUserId).OfType<string>(), ct);
        var answerable = await questions.AnswerableAsync(orgId, userId, runs.Where(run => waits.ContainsKey(run.Id)).Select(run => (waits[run.Id], run)).ToList(), ct);
        return runs.Select(run => new AgentRunView(run, flows[run.FlowId].Name, labels.GetValueOrDefault(run.SubjectId), waits.GetValueOrDefault(run.Id))
        {
            Assignee = run.TakenOverByUserId is { } person ? new AgentRunAssignee(names.GetValueOrDefault(person), person == userId) : null,
            CanAnswer = waits.TryGetValue(run.Id, out var wait) && answerable.Contains(wait.Id),
        }).ToList();
    }

    private async Task<IReadOnlyDictionary<string, bool?>> ChecksAsync(AgentRun run, AgentFlowDefinition definition, CancellationToken ct)
    {
        var values = new Dictionary<string, bool?>(StringComparer.Ordinal);
        var subject = AgentRunState.CaseOf(run);
        var houses = await db.AgentFlows.AsNoTracking().Where(f => f.Id == run.FlowId).Select(f => f.PropertyIds).FirstOrDefaultAsync(ct);
        foreach (var code in definition.Goal?.Checks ?? [])
        {
            if (code == AgentFlowPlanner.StepsCompletedCheck)
                values[code] = run.Status == AgentRunStatus.Done ? true : run.IsActive ? null : false;
            else if (run.Status == AgentRunStatus.Done)
                values[code] = true;
            else if (checks.Find(code) is { } check)
                values[code] = (await check.EvaluateAsync(new AgentCheckContext(run.OrgId, subject, run.OwnerUserId, clock.GetUtcNow().UtcDateTime, run.Deadline, DryRun: true, PropertyIds: houses, StartedAt: run.StartedAt), ct)).Passed;
            else
                values[code] = null;
        }

        return values;
    }

    private static NotFoundException QuestionNotFound() => new("The question was not found") { Code = "agent_question_not_found", MessageKey = "AgentQuestionNotFound" };
}
