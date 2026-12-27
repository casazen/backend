using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Infrastructure.Agents.Services.Routines;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// One tick is one step: look at the case again, decide what comes next with no AI, do it, save it together with the plan of the next one. Nothing lives in memory between two
/// ticks, so a restart loses nothing and repeats nothing: the step that was under way comes back with the same key.
/// </summary>
public sealed class AgentRunEngine(
    AppDbContext db,
    AgentStepDispatcher dispatcher,
    IAgentGoalCheckCatalog checks,
    IAgentAccess access,
    IAgentReachReader reaches,
    IAgentFlowOwnership ownership,
    IAgentSubjects subjects,
    IAgentQuestions questions,
    IAgentRunStarter starter,
    IAgentRealtimePublisher realtime,
    AgentBell bell,
    IFeatureFlags featureFlags,
    IConfiguration configuration,
    IOptions<AgentEngineOptions> options,
    TimeProvider clock,
    ILogger<AgentRunEngine> logger) : IAgentRunEngine
{
    /// <summary>The key of the waits of the flow itself, which belong to no step. No step can be called like this.</summary>
    public const string FlowKey = "@flow";

    public const int MaxIdleSteps = 3;

    private const int MaxSkipsPerTick = AgentFlowDefinitionValidator.MaxSteps + 1;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AfterUnanswered = TimeSpan.FromMinutes(30);

    // The AI or the person did not answer, and nothing is wrong with the case: a flow that goes on after a failure does its other steps without them.
    private static readonly HashSet<string> NobodyThere = new(StringComparer.Ordinal)
    {
        AgentReasons.AiUnavailable, AgentReasons.AiOutOfCredit, AgentReasons.AiAnswerInvalid, AgentReasons.TokenLimit, AgentReasons.FlowDayLimit, AgentReasons.DecisionLimit,
        AgentReasons.ConfirmExpired,
    };

    private static readonly TimeSpan EarlyTolerance = TimeSpan.FromSeconds(1);

    public async Task<AgentTickResult> TickAsync(Guid runId, CancellationToken ct)
    {
        if (!featureFlags.IsOn(FeatureFlags.AgentEngine))
            return AgentTickResult.NothingToDo;

        var head = await db.AgentRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => new { r.OrgId, r.SubjectType, r.SubjectId }).FirstOrDefaultAsync(ct);
        if (head is null)
            return AgentTickResult.NothingToDo;

        await using var turn = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(
            db, PostgresAdvisoryLocks.Scope.AgentSubject, $"{head.OrgId:N}:{head.SubjectType}:{head.SubjectId:N}", ct);
        if (turn is null)
            return AgentTickResult.Busy;

        var run = await db.AgentRuns.FirstAsync(r => r.Id == runId, ct);
        await db.Entry(run).ReloadAsync(ct);
        if (!run.IsActive)
            return AgentTickResult.Closed;

        var now = clock.GetUtcNow().UtcDateTime;
        if (run.Status == AgentRunStatus.Running && (run.NextStepAt is not { } due || due > now + EarlyTolerance))
            return AgentTickResult.NothingToDo;

        using var trace = run.Status == AgentRunStatus.Running ? AgentTelemetry.StartRun(run) : null;
        if (await LoadAsync(run, now, ct) is not { } tick)
            return run.IsActive ? AgentTickResult.NothingToDo : AgentTickResult.Closed;

        return run.Status == AgentRunStatus.Running ? await StepAsync(tick, ct) : await LookAgainAsync(tick, ct);
    }

    private sealed record Tick(AgentRun Run, AgentFlow Flow, AgentFlowDefinition Definition, AgentRunState State, DateTime Now)
    {
        public AgentSubject Subject => AgentRunState.CaseOf(Run, State);

        public AgentFlowLimits Limits => Definition.Limits ?? new AgentFlowLimits();
    }

    // What has to be true before anything else is looked at. Null when the run was closed or put aside here.
    private async Task<Tick?> LoadAsync(AgentRun run, DateTime now, CancellationToken ct)
    {
        var state = AgentJson.Read<AgentRunState>(run.StateJson) ?? new AgentRunState();
        var flow = await db.AgentFlows.FirstAsync(f => f.Id == run.FlowId, ct);
        var json = await db.AgentFlowVersions.AsNoTracking().Where(v => v.Id == run.FlowVersionId).Select(v => v.DefinitionJson).FirstAsync(ct);
        if (AgentFlowDefinition.FromStored(json) is not { } definition)
        {
            await CloseAsync(run, AgentRunStatus.HandedOver, AgentReasons.FlowInvalid, now, ct);
            return null;
        }

        var tick = new Tick(run, flow, definition, state, now);
        if (flow.DeletedAt is not null)
        {
            await CloseAsync(run, AgentRunStatus.Cancelled, AgentReasons.FlowDeleted, now, ct);
            return null;
        }

        if (flow.Status != AgentFlowStatus.Active)
        {
            if (run.Status == AgentRunStatus.Running)
            {
                run.NextStepAt = null;
                run.StatusCode = AgentReasons.FlowPaused;
                await db.SaveChangesAsync(ct);
            }

            return null;
        }

        if (!await CommercialModuleAccess.HasAsync(db, run.OrgId, CommercialAddon.Ai, configuration, ct))
        {
            await CloseAsync(run, AgentRunStatus.HandedOver, AgentReasons.ModuleMissing, now, ct);
            return null;
        }

        if (await reaches.ReachAsync(run.OrgId, flow.OwnerUserId, ct) is null && await ownership.HandOverFlowAsync(flow, AgentOwnerLoss.Left, ct) is null)
        {
            await CloseAsync(run, AgentRunStatus.HandedOver, AgentReasons.OwnerMissing, now, ct);
            return null;
        }

        run.OwnerUserId = flow.OwnerUserId;
        if (!await access.CanAsync(run.OrgId, flow.OwnerUserId, HostPermissions.AgentsWrite, run.PropertyId, ct) && !await PassAsync(flow, run, ct))
        {
            await CloseAsync(run, AgentRunStatus.HandedOver, AgentReasons.OwnerNoAccess, now, ct);
            return null;
        }

        if (await subjects.ReadAsync(run.OrgId, run.SubjectType, run.SubjectId, ct) is not { } subject || (subject.IsOver && !AgentRunStarter.WorksOnCancelled(await AgentRoutineStart.FillAsync(db, run.OrgId, definition, ct))))
        {
            await CloseAsync(run, AgentRunStatus.Cancelled, AgentReasons.SubjectGone, now, ct);
            return null;
        }

        await FollowCaseAsync(tick, ct);
        return tick;
    }

    // The owner is still in the team and may no longer work on this case. A flow that names the house, or whose owner may no longer run flows at all, passes to an administrator
    // and goes on, as the flow of who left does. A flow without a list follows the houses of its owner and stays theirs: the case stops, and who is told is an administrator,
    // because the owner cannot open it.
    private async Task<bool> PassAsync(AgentFlow flow, AgentRun run, CancellationToken ct)
    {
        var followsTheOwner = run.PropertyId is { } house && flow.PropertyIds?.Contains(house) != true
            && await access.CanAsync(run.OrgId, flow.OwnerUserId, HostPermissions.AgentsWrite, null, ct);
        if (followsTheOwner)
        {
            run.OwnerUserId = await ownership.AdministratorAsync(run.OrgId, flow.OwnerUserId, ct) ?? run.OwnerUserId;
            return false;
        }

        if (await ownership.HandOverFlowAsync(flow, AgentOwnerLoss.NoAccess, ct) is not { } next)
            return false;

        run.OwnerUserId = next;
        return await access.CanAsync(run.OrgId, next, HostPermissions.AgentsWrite, run.PropertyId, ct);
    }

    // Only when the case moved: a deadline given again by the person who resumed the run stays.
    private async Task FollowCaseAsync(Tick tick, CancellationToken ct)
    {
        var (run, state) = (tick.Run, tick.State);
        var dueBy = await AgentRunDeadline.DueByAsync(subjects, run.OrgId, tick.Subject, tick.Definition, ct);
        if (dueBy == state.DueBy)
            return;

        state.DueBy = dueBy;
        run.Deadline = await AgentRunDeadline.OfAsync(db, run.OrgId, tick.Definition, dueBy, run.StartedAt, options.Value, ct);
        run.StateJson = AgentJson.Serialize(state);
        if (await db.AgentWaits.FirstOrDefaultAsync(w => w.RunId == run.Id && w.ResolvedAt == null, ct) is { } open
            && (open.Deadline > run.Deadline || open.Kind is AgentWaitKind.Event or AgentWaitKind.Time))
            open.Deadline = run.Deadline;
    }

    // Something happened to the case of a run that waits: the wait stays, but a goal reached by another way ends it.
    private async Task<AgentTickResult> LookAgainAsync(Tick tick, CancellationToken ct)
    {
        if (await GoalAsync(tick, finished: false, ct) is GoalState.Reached)
            return await CloseAsync(tick.Run, AgentRunStatus.Done, AgentReasons.GoalReached, tick.Now, ct);
        if (tick.Run.Status == AgentRunStatus.WaitingPerson && await DropPastQuestionAsync(tick, ct))
            return AgentTickResult.Stepped;

        if (db.ChangeTracker.HasChanges())
            await db.SaveChangesAsync(ct);
        return AgentTickResult.Waiting;
    }

    // The flow asked because of something that is over, like a supplier that answered in the meantime: nobody has to reply any more, and the question can come back.
    private async Task<bool> DropPastQuestionAsync(Tick tick, CancellationToken ct)
    {
        var (run, state) = (tick.Run, tick.State);
        var open = await db.AgentWaits.AsNoTracking()
            .Where(w => w.RunId == run.Id && w.ResolvedAt == null && w.StepKey == FlowKey && w.Kind == AgentWaitKind.Confirmation)
            .Select(w => new { w.Id, w.Code })
            .FirstOrDefaultAsync(ct);
        if (open is null || checks.Find(open.Code) is null || await PassesAsync(tick, open.Code, ct) == true)
            return false;

        state.Asked.Remove(open.Code);
        run.StateJson = AgentJson.Serialize(state);
        return await questions.WakeAsync(run.OrgId, open.Id, AgentAnswerOptions.Event, null, ct);
    }

    private async Task<AgentTickResult> StepAsync(Tick tick, CancellationToken ct)
    {
        var (run, state, now) = (tick.Run, tick.State, tick.Now);
        var wait = await db.AgentWaits.AsNoTracking().Where(w => w.RunId == run.Id && w.ResolvedAt != null).OrderByDescending(w => w.ResolvedAt).ThenByDescending(w => w.CreatedAt).FirstOrDefaultAsync(ct);
        var answer = wait is { Option: { } option } && wait.Id != state.UsedWaitId
            ? new AgentStepAnswer(wait.Kind, wait.Code, option, wait.ValueJson is null ? null : AgentJson.Read<Holder>($$"""{"value":{{wait.ValueJson}}}""")?.Value, wait.ResolvedByUserId)
            : null;

        if (answer is not null && wait!.StepKey == FlowKey)
        {
            state.UsedWaitId = wait.Id;
            if (wait.Kind == AgentWaitKind.Confirmation && answer.Option is AgentAnswerOptions.Reject or AgentAnswerOptions.Expired)
                return await CloseAsync(run, AgentRunStatus.HandedOver, answer.Option == AgentAnswerOptions.Expired ? AgentReasons.ConfirmExpired : AgentReasons.TakenOver, now, ct, state);
            answer = null;
        }

        if (await GoalAsync(tick, finished: false, ct) is GoalState.Reached)
            return await CloseAsync(run, AgentRunStatus.Done, AgentReasons.GoalReached, now, ct, state);
        if (now >= run.Deadline)
            return await CloseAsync(run, AgentRunStatus.HandedOver, AgentReasons.DeadlinePassed, now, ct, state);

        var conditions = await ConditionsAsync(tick, ct);
        // Not while a step has the answer of a person to read: the new question would take its place. An hour or an event says nothing the step does not look at again by itself.
        var answered = answer is { Option: not (AgentAnswerOptions.Event or AgentAnswerOptions.Time) };
        foreach (var code in tick.Definition.Ask.Where(code => !answered && conditions.ContainsKey(code)))
        {
            if (conditions[code] && state.Asked.Add(code))
                return await SuspendAsync(tick, null, FlowKey, FlowQuestion(tick, code), now, ct);
        }

        for (var skipped = 0; skipped < MaxSkipsPerTick; skipped++)
        {
            var plan = AgentFlowPlanner.Next(tick.Definition, state, conditions);
            if (plan.Kind == AgentPlanKind.Finished)
                return await FinishAsync(tick, ct);
            if (plan.Kind == AgentPlanKind.Run)
                return await RunStepAsync(tick, plan.Step!, answer, wait, ct);

            var step = state.Of(plan.Step!.Key);
            step.State = AgentStepState.Skipped;
            step.Outcome = AgentStepOutcome.Skipped;
            db.AgentSteps.Add(NewRow(tick, plan.Step, now, AgentStepOutcome.Skipped, AgentReasons.ConditionNotMet));
        }

        throw new InvalidOperationException($"The plan of agent run {run.Id} does not end.");
    }

    private async Task<AgentTickResult> RunStepAsync(Tick tick, AgentFlowStep step, AgentStepAnswer? answer, AgentWait? wait, CancellationToken ct)
    {
        var (run, state, now) = (tick.Run, tick.State, tick.Now);
        var progress = state.Of(step.Key);
        progress.State = AgentStepState.Active;
        if (answer is not null && wait!.StepKey != step.Key)
            answer = null;

        var key = string.Create(CultureInfo.InvariantCulture, $"{run.Id:N}:{step.Key}:{progress.Visit}.{progress.Action}");
        var rows = await db.AgentSteps.Where(s => s.RunId == run.Id).OrderByDescending(s => s.Number).Take(1).ToListAsync(ct);
        var last = rows.FirstOrDefault(row => row.IdempotencyKey == key);

        // The same step that goes on (after a restart, a retry, an event or an hour it waited for) is one line of the history and one step of the limit.
        var goesOn = last is not null && (last.Outcome is null or AgentStepOutcome.Retried || answer is { Option: AgentAnswerOptions.Event or AgentAnswerOptions.Time });
        var chooses = step.Kind == AgentStepKind.Agent && progress.Memory.Pending is null;
        if (!goesOn && !chooses && run.StepsUsed - state.StepsBefore >= tick.Limits.MaxSteps)
            return await CloseAsync(run, AgentRunStatus.HandedOver, AgentReasons.StepLimit, now, ct, state);

        var number = goesOn ? last!.Number : state.NextNumber;
        AgentStep? row = null;
        if (goesOn)
        {
            row = last!;
            row.Attempts++;
            row.Outcome = null;
            row.ReasonCode = null;
            row.CompletedAt = null;
        }
        else if (!chooses)
        {
            db.AgentSteps.Add(row = NewRow(tick, step, now));
            row.IdempotencyKey = key;
            run.StepsUsed++;
        }

        progress.Memory.StartedAt ??= now;
        // Written before the action: after a crash the history says what was under way, and the limit has already counted it.
        run.StateJson = AgentJson.Serialize(state);
        await db.SaveChangesAsync(ct);

        var decisions = tick.Definition.Loop?.MaxAiDecisions ?? AgentFlowDefinitionValidator.HighestDecisionLimit;
        var context = new AgentStepContext(
            run.OrgId, run.Id, run.FlowId, run.FlowVersionId, tick.Flow.Name, tick.Definition, step, tick.Subject, run.OwnerUserId, number, key,
            AgentFlowRules.LimitsOf(tick.Flow, tick.Definition, step.Tools, run.DryRun) with { ToolVersions = await AgentFunctionPins.OfAsync(db, run.OrgId, run.FlowVersionId, ct) },
            await AgentWebhookInbox.OutputsAsync(db, run, state, ct), progress.Memory, answer, now, run.Deadline,
            tick.Limits.MaxTokens - (run.TokensUsed - state.TokensBefore), decisions - (run.AiDecisions - state.DecisionsBefore), run.DryRun)
        {
            SaveMemory = token =>
            {
                run.StateJson = AgentJson.Serialize(state);
                return db.SaveChangesAsync(token);
            },
        };
        var result = await dispatcher.ExecuteAsync(context, ct);

        if (row is null && result.Progress != AgentStepProgress.Decided)
        {
            db.AgentSteps.Add(row = NewRow(tick, step, now));
            row.IdempotencyKey = key;
            run.StepsUsed++;
        }

        run.TokensUsed += result.Tokens;
        run.AiDecisions += result.AiDecisions;
        if (row is not null)
            Write(row, result);
        if (answer is not null && !(result.Progress == AgentStepProgress.Failed && result.Transient))
            state.UsedWaitId = wait!.Id;

        return await ApplyAsync(tick, step, progress, row, result, ct);
    }

    private async Task<AgentTickResult> ApplyAsync(Tick tick, AgentFlowStep step, AgentStepProgressState progress, AgentStep? row, AgentStepResult result, CancellationToken ct)
    {
        var (run, state) = (tick.Run, tick.State);
        var now = clock.GetUtcNow().UtcDateTime;
        if (result.Progress is not (AgentStepProgress.Decided or AgentStepProgress.Suspended))
            run.IdleSteps = result.Changed ? 0 : run.IdleSteps + 1;

        switch (result.Progress)
        {
            case AgentStepProgress.Decided:
                return await ContinueAsync(tick, now, row, ct);

            case AgentStepProgress.Suspended:
                return await SuspendAsync(tick, row, step.Key, result.Wait ?? throw new InvalidOperationException($"The {step.Kind} step suspended without saying what it waits for."), now, ct);

            case AgentStepProgress.Again:
                progress.Action++;
                progress.Retries = 0;
                return run.IdleSteps >= MaxIdleSteps
                    ? await CloseAsync(run, AgentRunStatus.HandedOver, AgentReasons.NoProgress, now, ct, state, row)
                    : await ContinueAsync(tick, now, row, ct);

            case AgentStepProgress.Completed:
                End(progress, AgentStepState.Done, result.Outcome);
                progress.Output = result.Output;
                return await ContinueAsync(tick, now, row, ct);

            case AgentStepProgress.Rejected:
                return await RejectAsync(tick, step, progress, row, result, now, ct);

            case AgentStepProgress.HandOver when GoesOnAlone(tick.Definition) && NobodyThere.Contains(result.ReasonCode):
                return await FailAsync(tick, step, progress, row, result, now, ct);

            case AgentStepProgress.HandOver:
                return await CloseAsync(run, AgentRunStatus.HandedOver, result.ReasonCode, now, ct, state, row);

            default:
                return await FailAsync(tick, step, progress, row, result, now, ct);
        }
    }

    private async Task<AgentTickResult> RejectAsync(
        Tick tick, AgentFlowStep step, AgentStepProgressState progress, AgentStep? row, AgentStepResult result, DateTime now, CancellationToken ct)
    {
        if (step.OnReject is { } back)
        {
            progress.Revisions++;
            if (progress.Revisions > Math.Min(back.Max, tick.Definition.Loop?.MaxRevisions ?? back.Max))
                return await CloseAsync(tick.Run, AgentRunStatus.HandedOver, AgentReasons.RevisionLimit, now, ct, tick.State, row);

            AgentFlowPlanner.SendBack(tick.Definition, tick.State, back.To, ReasonOf(result));
            return await ContinueAsync(tick, now, row, ct);
        }

        if (AgentFlowRules.IsLookedAt(tick.Definition, step.Key, AgentStepOutcome.Rejected))
        {
            End(progress, AgentStepState.Done, AgentStepOutcome.Rejected);
            return await ContinueAsync(tick, now, row, ct);
        }

        // A no to a confirmation is the decision of the person, not something left to do.
        return await CloseAsync(tick.Run, step.Kind == AgentStepKind.Confirm ? AgentRunStatus.Cancelled : AgentRunStatus.HandedOver, result.ReasonCode, now, ct, tick.State, row);
    }

    private async Task<AgentTickResult> FailAsync(
        Tick tick, AgentFlowStep step, AgentStepProgressState progress, AgentStep? row, AgentStepResult result, DateTime now, CancellationToken ct)
    {
        if (result.Transient && progress.Retries == 0 && tick.Definition.Loop?.OnTransientError != AgentLoopRules.HandOver)
        {
            progress.Retries++;
            if (row is not null)
                row.Outcome = AgentStepOutcome.Retried;
            return await ContinueAsync(tick, now + RetryDelay, row, ct);
        }

        var rule = tick.Definition.Loop?.OnFailure;
        if (rule == AgentLoopRules.Continue || AgentFlowRules.IsLookedAt(tick.Definition, step.Key, AgentStepOutcome.Failed))
        {
            End(progress, AgentStepState.Failed, AgentStepOutcome.Failed);
            return IsStuck(tick.Run)
                ? await CloseAsync(tick.Run, AgentRunStatus.HandedOver, AgentReasons.NoProgress, now, ct, tick.State, row)
                : await ContinueAsync(tick, now, row, ct);
        }

        return await CloseAsync(tick.Run, rule == AgentLoopRules.Stop ? AgentRunStatus.Failed : AgentRunStatus.HandedOver, result.ReasonCode, now, ct, tick.State, row);
    }

    private static bool GoesOnAlone(AgentFlowDefinition definition) => definition.Loop?.OnFailure == AgentLoopRules.Continue;

    private static bool IsStuck(AgentRun run) => run.IdleSteps >= MaxIdleSteps;

    private async Task<AgentTickResult> FinishAsync(Tick tick, CancellationToken ct)
    {
        var (run, state, now) = (tick.Run, tick.State, tick.Now);
        if (await GoalAsync(tick, finished: true, ct) is GoalState.Reached)
            return await CloseAsync(run, AgentRunStatus.Done, tick.Definition.Goal?.Checks is { Count: > 0 } ? AgentReasons.GoalReached : AgentReasons.StepsDone, now, ct, state);

        // The work is done but its result is not there yet: it comes with an event about the case, or by itself.
        return await SuspendAsync(
            tick, null, FlowKey,
            new AgentWaitRequest(AgentWaitKind.Event, AgentReasons.GoalPending) { WakeAt = now.AddMinutes(options.Value.GoalRecheckMinutes), Deadline = run.Deadline },
            now, ct);
    }

    private async Task<AgentTickResult> ContinueAsync(Tick tick, DateTime nextStepAt, AgentStep? row, CancellationToken ct)
    {
        var run = tick.Run;
        run.NextStepAt = nextStepAt;
        run.StateJson = AgentJson.Serialize(tick.State);
        if (!await SaveAsync(run, row, ct))
            return AgentTickResult.Closed;

        if (nextStepAt <= clock.GetUtcNow().UtcDateTime)
            await starter.ScheduleAsync(run.OrgId, run.Id, ct);
        return AgentTickResult.Stepped;
    }

    private async Task<AgentTickResult> SuspendAsync(Tick tick, AgentStep? row, string stepKey, AgentWaitRequest request, DateTime now, CancellationToken ct)
    {
        var run = tick.Run;
        var forPerson = request.Kind is AgentWaitKind.Confirmation or AgentWaitKind.Reply or AgentWaitKind.PersonalAccess;
        var deadline = request.Deadline ?? (forPerson ? now.AddHours(options.Value.QuestionHours) : run.Deadline);

        // The same wait that starts again (an hour that came too early, an event that was not the one) is one row, however many times it is looked at.
        var wait = forPerson
            ? null
            : await db.AgentWaits.Where(w => w.RunId == run.Id && w.StepKey == stepKey && w.Kind == request.Kind && w.Code == request.Code && w.ResolvedByUserId == null)
                .OrderByDescending(w => w.CreatedAt).FirstOrDefaultAsync(ct);
        if (wait is null)
            db.AgentWaits.Add(wait = new AgentWait { OrgId = run.OrgId, RunId = run.Id, StepKey = stepKey, Kind = request.Kind, Code = request.Code, CreatedAt = now });

        wait.EventType = request.EventType;
        wait.EventEntityId = request.EventEntityId;
        wait.WakeAt = request.WakeAt;
        // A flow that goes on alone needs the time to do it after a question nobody answered.
        var latest = forPerson && GoesOnAlone(tick.Definition) && run.Deadline - AfterUnanswered is var before && before > now ? before : run.Deadline;
        wait.Deadline = deadline < latest ? deadline : latest;
        wait.QuestionJson = request.Question is null ? null : AgentJson.Serialize(request.Question);
        wait.Tool = request.Tool;
        wait.InputHash = request.InputHash;
        wait.Amount = request.Question?.Amount;
        wait.Currency = request.Question?.Currency;
        wait.ResolvedAt = null;
        wait.ResolutionCode = null;
        wait.Option = null;
        wait.ValueJson = null;

        run.Status = forPerson ? AgentRunStatus.WaitingPerson : AgentRunStatus.Waiting;
        run.StatusCode = request.Code;
        run.NextStepAt = null;
        if (forPerson)
        {
            using var asked = AgentTelemetry.Start(AgentTelemetry.Confirmation);
            asked?.SetTag(AgentTelemetryNames.Reason, request.Code).SetTag(AgentTelemetryNames.Tool, request.Tool);
        }

        AgentTelemetry.EndStretch(run);
        if (tick.State.UsedWaitId == wait.Id)
            tick.State.UsedWaitId = null;
        run.StateJson = AgentJson.Serialize(tick.State);
        if (!await SaveAsync(run, row, ct))
            return AgentTickResult.Closed;

        logger.LogInformation(
            "Agent run {RunId} of org {OrgId} waits: {Kind} {Code}, trace {TraceId}", run.Id, run.OrgId, wait.Kind, wait.Code, AgentTelemetry.CurrentTraceId());
        if (request.Question is not null)
            await questions.PublishAsync(run.OrgId, wait.Id, ct);
        else if (await AgentWaitMatcher.AlreadyCameAsync(db, run, wait, row?.StartedAt ?? now, ct))
            await questions.WakeAsync(run.OrgId, wait.Id, AgentAnswerOptions.Event, null, ct);

        await realtime.RunChangedAsync(run.OrgId, run.Id, run.FlowId, run.PropertyId, run.Status, ct);
        return AgentTickResult.Waiting;
    }

    private async Task<AgentTickResult> CloseAsync(
        AgentRun run, AgentRunStatus status, string code, DateTime now, CancellationToken ct, AgentRunState? state = null, AgentStep? row = null)
    {
        var open = await db.AgentWaits.FirstOrDefaultAsync(w => w.RunId == run.Id && w.ResolvedAt == null, ct);
        if (open is not null)
        {
            open.ResolvedAt = now;
            open.ResolutionCode = code;
        }

        run.Status = status;
        run.StatusCode = code;
        run.EndedAt = now;
        run.NextStepAt = null;
        AgentTelemetry.EndStretch(run);
        if (state is not null)
            run.StateJson = AgentJson.Serialize(state);
        if (!await SaveAsync(run, row, ct))
            return AgentTickResult.Closed;

        AgentMetrics.RunEnded(run);
        logger.LogInformation(
            "Agent run {RunId} of org {OrgId} ended: {Status} {Code}, {Steps} steps, {Tokens} tokens, trace {TraceId}",
            run.Id, run.OrgId, status, code, run.StepsUsed, run.TokensUsed, AgentTelemetry.CurrentTraceId());
        if (open is not null)
            await questions.WithdrawAsync(run.OrgId, open.Id, ct);
        if (status is AgentRunStatus.HandedOver or AgentRunStatus.Failed)
            await bell.RingAsync(run, AgentNotificationTypes.HandedOver, $"agent-run:{run.Id:N}:{status}:{now:yyyyMMddHHmmss}", ct);
        await realtime.RunChangedAsync(run.OrgId, run.Id, run.FlowId, run.PropertyId, status, ct);
        return AgentTickResult.Closed;
    }

    // False when a person took the run over or stopped it while the step was under way: what the step did stays in the history, the plan of the engine does not.
    private async Task<bool> SaveAsync(AgentRun run, AgentStep? row, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            var current = await db.AgentRuns.AsNoTracking().FirstAsync(r => r.Id == run.Id, ct);
            if (current.IsActive)
                throw;

            logger.LogInformation("Agent run {RunId} of org {OrgId} was closed by a person during a step", run.Id, run.OrgId);
            if (row is null)
                return false;

            if (await db.AgentSteps.AsNoTracking().AnyAsync(s => s.Id == row.Id, ct))
                db.AgentSteps.Update(row);
            else
                db.AgentSteps.Add(row);
            await db.SaveChangesAsync(ct);
            return false;
        }
    }

    private enum GoalState
    {
        Pending,
        Reached,
    }

    private async Task<GoalState> GoalAsync(Tick tick, bool finished, CancellationToken ct)
    {
        var codes = tick.Definition.Goal?.Checks ?? [];
        if (!finished && (codes.Count == 0 || codes.Contains(AgentFlowPlanner.StepsCompletedCheck)))
            return GoalState.Pending;

        foreach (var code in codes.Where(code => code != AgentFlowPlanner.StepsCompletedCheck))
        {
            if (await PassesAsync(tick, code, ct) != true)
                return GoalState.Pending;
        }

        return GoalState.Reached;
    }

    private async Task<Dictionary<string, bool>> ConditionsAsync(Tick tick, CancellationToken ct)
    {
        var asked = tick.Definition.Ask.Where(code => !tick.State.Asked.Contains(code) && (code == AgentReasons.DeadlineAtRisk || checks.Find(code) is not null));
        var values = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var code in AgentFlowPlanner.Conditions(tick.Definition, tick.State).Concat(asked).Distinct(StringComparer.Ordinal))
        {
            values[code] = code == AgentReasons.DeadlineAtRisk
                ? tick.Now >= tick.Run.Deadline.AddHours(-options.Value.DeadlineRiskHours)
                : await PassesAsync(tick, code, ct) == true;
        }

        return values;
    }

    private async Task<bool?> PassesAsync(Tick tick, string code, CancellationToken ct)
    {
        if (checks.Find(code) is not { } check)
            return null;

        var result = await check.EvaluateAsync(new AgentCheckContext(tick.Run.OrgId, tick.Subject, tick.Run.OwnerUserId, tick.Now, tick.Run.Deadline, tick.Run.DryRun, MaxAmount: tick.Flow.MaxAmount, Currency: tick.Limits.Currency, PropertyIds: tick.Flow.PropertyIds, StartedAt: tick.Run.StartedAt), ct);
        tick.Run.TokensUsed += result.Tokens;
        return result.Passed;
    }

    private static AgentWaitRequest FlowQuestion(Tick tick, string code) => new(AgentWaitKind.Confirmation, code)
    {
        Question = new AgentQuestion(
            code,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["flow"] = tick.Flow.Name },
            [new AgentQuestionOption(AgentAnswerOptions.Approve, Primary: true), new AgentQuestionOption(AgentAnswerOptions.Reject)]),
    };

    private static void End(AgentStepProgressState progress, AgentStepState state, AgentStepOutcome outcome)
    {
        progress.State = state;
        progress.Outcome = outcome;
        progress.Action++;
        progress.Retries = 0;
        progress.Memory.Pending = null;
        progress.Memory.Note = null;
        progress.Memory.Script = null;
    }

    private static string ReasonOf(AgentStepResult result) =>
        result.Facts.TryGetValue("reason", out var reason) && reason.Length > 0 ? $"The work was refused ({result.ReasonCode}): {reason}" : $"The work was refused: {result.ReasonCode}";

    private static AgentStep NewRow(Tick tick, AgentFlowStep step, DateTime now, AgentStepOutcome? outcome = null, string? code = null)
    {
        var number = tick.State.NextNumber++;
        return new AgentStep
        {
            OrgId = tick.Run.OrgId,
            RunId = tick.Run.Id,
            Number = number,
            StepKey = step.Key,
            Kind = step.Kind,
            AgentName = step.AgentName,
            IdempotencyKey = string.Create(CultureInfo.InvariantCulture, $"{tick.Run.Id:N}:{step.Key}:{number}"),
            Outcome = outcome,
            ReasonCode = code,
            StartedAt = now,
            CompletedAt = outcome is null ? null : now,
            TraceId = AgentTelemetry.CurrentTraceId(),
        };
    }

    private void Write(AgentStep row, AgentStepResult result)
    {
        row.Outcome = result.Outcome;
        row.ReasonCode = result.ReasonCode.Length <= AgentStep.CodeMaxLength ? result.ReasonCode : result.ReasonCode[..AgentStep.CodeMaxLength];
        row.Tool = result.Tool;
        row.ToolVersion = result.ToolVersion;
        row.InputJson = result.Input is { } input ? AgentJson.Serialize(input) : null;
        row.InputHash = result is { Input: { } hashed, Tool: { } tool } ? AgentJson.Fingerprint(tool, hashed) : null;
        row.OutputJson = result.Output is { } output ? AgentJson.Serialize(output) : null;
        row.DetailJson = result.Facts.Count == 0 ? null : AgentJson.Serialize(result.Facts);
        row.EvidenceJson = result.Evidence.Count == 0 ? null : AgentJson.Serialize(result.Evidence);
        row.Tokens += result.Tokens;
        row.CompletedAt = clock.GetUtcNow().UtcDateTime;
        row.TraceId = AgentTelemetry.CurrentTraceId() ?? row.TraceId;
    }

    private sealed record Holder(JsonElement? Value);
}
