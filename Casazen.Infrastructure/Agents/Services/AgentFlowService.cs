using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services.Builtins;
using Casazen.Infrastructure.Agents.Services.Routines;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentFlowService(
    AppDbContext db,
    AgentVocabulary vocabulary,
    IAgentToolCatalog catalog,
    IAgentAccess access,
    IAgentReachReader reaches,
    IAgentSettingsService settings,
    IAgentRunStarter starter,
    AgentRunCloser closer,
    IAgentRoutineFlows routineFlows,
    AgentRoutineLinks routineLinks,
    AgentRoutineRuns routineRuns,
    AgentBuiltins builtins,
    IFeatureFlags featureFlags,
    IEnumerable<IAgentScriptAnalyzer> analyzers,
    TimeProvider clock,
    ILogger<AgentFlowService> logger) : IAgentFlowService
{
    public const int StatsDays = 30;
    public const int MaxFlows = 200;
    public const int MaxDetailVersions = 50;

    public async Task<IReadOnlyList<AgentFlowView>> ListAsync(Guid orgId, string userId, AgentFlowFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var reach = await ReachOrThrowAsync(orgId, userId, ct);
        await routineFlows.EnsureAsync(orgId, ct);
        var flows = await db.AgentFlows.AsNoTracking()
            .Where(flow => flow.OrgId == orgId && flow.DeletedAt == null && flow.BuiltinKey == null && (filter.Status == null || flow.Status == filter.Status))
            .OrderBy(flow => flow.Name).ThenBy(flow => flow.Id)
            .ToListAsync(ct);
        var views = await ViewsAsync(orgId, userId, reach, flows.Where(flow => AgentFlowRules.CanSee(flow, userId, reach)).ToList(), ct);
        var text = filter.Text?.Trim();
        return views.Where(IsShown)
            .Concat((await builtins.ListAsync(orgId, userId, reach, ct)).Where(view => filter.Status == null || view.Flow.Status == filter.Status))
            .Where(view => filter.Kind is not { } kind || view.Definition.Steps.Any(step => step.Kind == kind))
            .Where(view => string.IsNullOrEmpty(text)
                           || view.Flow.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase)
                           || view.Version.Goal.Contains(text, StringComparison.CurrentCultureIgnoreCase))
            .ToList();
    }

    public async Task<AgentFlowView> GetAsync(Guid orgId, string userId, Guid flowId, CancellationToken ct)
    {
        var reach = await ReachOrThrowAsync(orgId, userId, ct);
        if (AgentBuiltins.KeyOf(orgId, flowId) is not null)
            return await builtins.FindAsync(orgId, userId, reach, flowId, ct) ?? throw AgentErrors.FlowNotFound();

        await routineFlows.EnsureAsync(orgId, ct);
        var flow = await db.AgentFlows.AsNoTracking().FirstOrDefaultAsync(f => f.OrgId == orgId && f.Id == flowId && f.DeletedAt == null, ct);
        if (flow is null || !AgentFlowRules.CanSee(flow, userId, reach))
            throw AgentErrors.FlowNotFound();

        var view = (await ViewsAsync(orgId, userId, reach, [flow], ct))[0];
        var detail = await DetailAsync(orgId, userId, view, ct);
        return view with
        {
            Detail = detail,
            People = await AgentPeople.NamesAsync(
                db,
                view.People.Keys.Concat(detail.Versions.Select(version => version.AuthorUserId).Append(detail.Notice is null ? null : AgentNoticeItem.PreviousOwnerOf(detail.Notice)).OfType<string>()),
                ct),
        };
    }

    public async Task<AgentFlowView> CreateAsync(Guid orgId, string userId, AgentFlowDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var reach = await WriterOrThrowAsync(orgId, userId, ct);
        var rules = await settings.GetAsync(orgId, ct);
        var flowId = await InLockAsync(orgId, async () =>
        {
            var now = clock.GetUtcNow().UtcDateTime;
            var flow = new AgentFlow
            {
                OrgId = orgId,
                Autonomy = draft.Autonomy ?? rules.DefaultAutonomy,
                MaxAmount = draft.Definition.Limits?.MaxAmount ?? rules.DefaultMaxAmount,
                PropertyIds = await PropertiesOrThrowAsync(orgId, draft.PropertyIds, reach, ct),
                CreatedByUserId = userId,
                OwnerUserId = userId,
                CreatedAt = now,
            };
            // The flows of the routines are counted with the routines, which have a limit of their own.
            if (await db.AgentFlows.CountAsync(f => f.OrgId == orgId && f.DeletedAt == null && f.RoutineId == null && f.BuiltinKey == null, ct) >= MaxFlows)
                throw new DomainConflictException("agent_flows_too_many", "AgentFlowsTooMany", MaxFlows);

            await RenameAsync(flow, draft.Name, ct);
            db.AgentFlows.Add(flow);
            await AppendAsync(flow, draft.Definition, draft.Reason, draft.Author, userId, draft.Scripts, ct);
            await db.SaveChangesAsync(ct);
            return flow.Id;
        }, ct);
        return await GetAsync(orgId, userId, flowId, ct);
    }

    public Task<AgentFlowView> UpdateAsync(Guid orgId, string userId, Guid flowId, AgentFlowChange change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        return ChangeAsync(orgId, userId, flowId, async (flow, reach) =>
        {
            if (change.Name is not null)
            {
                await RenameAsync(flow, change.Name, ct);
                await routineLinks.RenameAsync(flow, userId, ct);
            }

            if (change.Autonomy is { } autonomy)
            {
                flow.Autonomy = autonomy;
                await routineLinks.FollowAutonomyAsync(flow, userId, ct);
            }

            if (change.MaxAmount is < 0 or > AgentOrgSettings.HighestMaxAmount)
                throw new DomainRuleException("agent_amount_invalid", "AgentAmountInvalid");
            if (change.ClearMaxAmount || change.MaxAmount is not null)
                flow.MaxAmount = change.ClearMaxAmount ? null : change.MaxAmount;
            if (change.PropertyIds is not null && (await DefinitionAsync(flow, ct)).IsOnlyRoutine())
                throw new DomainConflictException("agent_routine_every_house", "AgentRoutineEveryHouse");
            if (change.AllProperties || change.PropertyIds is not null)
                flow.PropertyIds = change.AllProperties ? null : await PropertiesOrThrowAsync(orgId, change.PropertyIds, reach, ct);
            if (change.OwnerId is { } owner && owner != flow.OwnerUserId)
                await GiveAsync(flow, owner, userId, reach, ct);
        }, ct);
    }

    public async Task DeleteAsync(Guid orgId, string userId, Guid flowId, CancellationToken ct)
    {
        await ChangeAsync(orgId, userId, flowId, async (flow, _) =>
        {
            flow.DeletedAt = clock.GetUtcNow().UtcDateTime;
            flow.Status = AgentFlowStatus.Paused;
            await routineLinks.RemoveAsync(flow, userId, ct);
        }, ct, readBack: false);
        var active = await db.AgentRuns.AsNoTracking().Where(run => run.OrgId == orgId && run.FlowId == flowId).Where(AgentFlowRules.IsActive).Select(run => run.Id).ToListAsync(ct);
        foreach (var runId in active)
            await closer.CloseAsync(orgId, runId, AgentRunStatus.Cancelled, AgentReasons.FlowDeleted, null, ct);
        logger.LogInformation("Agent flow {FlowId} of org {OrgId} removed, {Runs} runs stopped", flowId, orgId, active.Count);
    }

    public Task<AgentFlowView> AddVersionAsync(Guid orgId, string userId, Guid flowId, AgentVersionDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return ChangeAsync(orgId, userId, flowId, async (flow, _) =>
        {
            if (flow.ActiveVersion != draft.BaseVersion)
            {
                throw new DomainConflictException("flow_version_conflict", "AgentFlowVersionConflict")
                {
                    Extensions = new Dictionary<string, object?> { ["activeVersion"] = flow.ActiveVersion },
                };
            }

            FollowAmount(flow, await DefinitionAsync(flow, ct), draft.Definition);
            await AppendAsync(flow, draft.Definition, draft.Reason, draft.Author, userId, draft.Scripts, ct);
        }, ct);
    }

    public async Task<AgentFlowView> ActivateAsync(Guid orgId, string userId, Guid flowId, CancellationToken ct)
    {
        if (await SwitchBuiltinAsync(orgId, userId, flowId, on: true, ct))
            return await GetAsync(orgId, userId, flowId, ct);

        await ChangeAsync(orgId, userId, flowId, async (flow, _) =>
        {
            var definition = await DefinitionAsync(flow, ct);
            if (definition.IsOnlyRoutine() && flow is { RoutineId: not null, Status: AgentFlowStatus.Testing })
            {
                // Already on: what is asked is to stop trying and do it for real.
                flow.Autonomy = AgentAutonomy.Ask;
                await routineLinks.FollowAutonomyAsync(flow, userId, ct);
                return;
            }

            EnsureValid(definition);
            flow.Status = AgentFlowStatus.Active;
            flow.AttentionCode = null;
            await routineLinks.ApplyAsync(flow, definition, userId, activating: true, ct);
            await SyncTriggersAsync(flow, definition, ct);
            await routineLinks.SwitchAsync(flow, on: true, ct);
        }, ct, readBack: false);
        return await GetAsync(orgId, userId, flowId, ct);
    }

    // The runs under way stop at their next step and stay as they are until the flow starts again.
    public async Task<AgentFlowView> PauseAsync(Guid orgId, string userId, Guid flowId, CancellationToken ct)
    {
        if (await SwitchBuiltinAsync(orgId, userId, flowId, on: false, ct))
            return await GetAsync(orgId, userId, flowId, ct);

        return await ChangeAsync(orgId, userId, flowId, async (flow, _) =>
        {
            flow.Status = AgentFlowStatus.Paused;
            await routineLinks.EnsureSwitchableAsync(flow, userId, ct);
            await routineLinks.SwitchAsync(flow, on: false, ct);
        }, ct);
    }

    private async Task<bool> SwitchBuiltinAsync(Guid orgId, string userId, Guid flowId, bool on, CancellationToken ct)
    {
        if (AgentBuiltins.KeyOf(orgId, flowId) is null)
            return false;

        await builtins.SwitchAsync(orgId, userId, await WriterOrThrowAsync(orgId, userId, ct), flowId, on, ct);
        return true;
    }

    public async Task<AgentFlowView> RestoreAsync(Guid orgId, string userId, Guid flowId, int version, CancellationToken ct)
    {
        var waited = false;
        var view = await ChangeAsync(orgId, userId, flowId, async (flow, _) =>
        {
            if (!await db.AgentFlowVersions.AnyAsync(v => v.FlowId == flow.Id && v.Number == version, ct))
                throw new NotFoundException("The version of the flow was not found") { Code = "agent_flow_version_not_found", MessageKey = "AgentFlowVersionNotFound" };

            if ((await OutdatedAsync(orgId, [version], flow.Id, ct)).Contains(version))
                throw new DomainConflictException("agent_flow_version_outdated", "AgentFlowVersionOutdated");

            var before = await DefinitionAsync(flow, ct);
            flow.ActiveVersion = version;
            var definition = await DefinitionAsync(flow, ct);
            FollowAmount(flow, before, definition);
            EnsureValid(definition);
            await routineLinks.ApplyAsync(flow, definition, userId, activating: false, ct);
            await SyncTriggersAsync(flow, definition, ct);
            waited = flow is { Status: AgentFlowStatus.NeedsAttention, AttentionCode: { } code } && AgentFlowUpdateReasons.Stops.Contains(code);
        }, ct);

        // A release had stopped the flow, and the version chosen has all its functions: choosing it is also turning it on.
        return waited ? await ActivateAsync(orgId, userId, flowId, ct) : view;
    }

    public async Task<AgentFlowView> DuplicateAsync(Guid orgId, string userId, Guid flowId, string? name, CancellationToken ct)
    {
        if (AgentBuiltins.KeyOf(orgId, flowId) is not null)
            throw AgentBuiltins.ReadOnly();

        var source = await GetAsync(orgId, userId, flowId, ct);
        await WriterOrThrowAsync(orgId, userId, ct);
        var scripts = await db.AgentScripts.AsNoTracking().Where(script => script.OrgId == orgId && script.FlowVersionId == source.Version.Id).ToListAsync(ct);
        var definition = AgentFlowDefinition.FromStored(source.Version.DefinitionJson) ?? throw AgentErrors.Invalid(AgentFlowDefinitionValidator.Validate(source.Definition, vocabulary.Current()));
        definition = definition with { Limits = (definition.Limits ?? new AgentFlowLimits()) with { MaxAmount = source.Flow.MaxAmount } };
        var draft = new AgentFlowDraft(
            string.IsNullOrWhiteSpace(name) ? await CopyNameAsync(orgId, source.Flow.Name, ct) : name,
            definition,
            source.Flow.Autonomy,
            source.Flow.PropertyIds,
            Author: AgentVersionAuthor.Person,
            Scripts: scripts.Select(script => new AgentScriptDraft(script.StepKey, script.Code, script.Explanation, script.AllowedFunctions)).ToList());
        return AgentRoutineStart.RoutinesOf(definition).Count == 0 ? await CreateAsync(orgId, userId, draft, ct) : await DuplicateWithRoutinesAsync(orgId, userId, source.Flow, draft, ct);
    }

    // The copy works with copies of the routines, off: the ones of before go on where they are.
    private async Task<AgentFlowView> DuplicateWithRoutinesAsync(Guid orgId, string userId, AgentFlow source, AgentFlowDraft draft, CancellationToken ct)
    {
        var copyId = await InLockAsync(orgId, async () =>
        {
            var copies = new Dictionary<Guid, Guid>();
            Guid? own = null;
            foreach (var routineId in AgentRoutineStart.RoutinesOf(draft.Definition))
            {
                var isOwn = routineId == source.RoutineId;
                var title = isOwn ? draft.Name : await CopyNameAsync(orgId, await db.Routines.Where(r => r.OrgId == orgId && r.Id == routineId).Select(r => r.Name).FirstOrDefaultAsync(ct) ?? draft.Name, ct);
                var copy = await routineLinks.CopyAsync(orgId, routineId, title, userId, ct);
                copies[routineId] = copy;
                own = isOwn ? copy : own;
            }

            var definition = draft.Definition with
            {
                Steps = draft.Definition.Steps.Select(step => AgentRoutineStart.IdOf(step) is { } id && copies.TryGetValue(id, out var copied) ? step with { Routine = copied.ToString("D") } : step).ToList(),
            };
            if (own is not { } ownId)
                return (await CreateAsync(orgId, userId, draft with { Definition = definition }, ct)).Flow.Id;

            var flow = await db.AgentFlows.FirstAsync(f => f.OrgId == orgId && f.RoutineId == ownId && f.DeletedAt == null, ct);
            if (!definition.IsOnlyRoutine())
            {
                flow.PropertyIds = draft.PropertyIds is null ? null : [.. draft.PropertyIds];
                flow.MaxAmount = definition.Limits?.MaxAmount;
                flow.Autonomy = draft.Autonomy is { } autonomy and not AgentAutonomy.TestOnly ? autonomy : flow.Autonomy;
                await AppendAsync(flow, definition, draft.Reason, draft.Author, userId, draft.Scripts, ct);
                await db.SaveChangesAsync(ct);
            }

            return flow.Id;
        }, ct);
        return await GetAsync(orgId, userId, copyId, ct);
    }

    private async Task<AgentFlowView> ChangeAsync(Guid orgId, string userId, Guid flowId, Func<AgentFlow, AgentReach, Task> change, CancellationToken ct, bool readBack = true)
    {
        var reach = await WriterOrThrowAsync(orgId, userId, ct);
        if (AgentBuiltins.KeyOf(orgId, flowId) is not null)
            throw AgentBuiltins.ReadOnly();

        var asleep = new List<Guid>();
        await InLockAsync(orgId, async () =>
        {
            asleep = await db.AgentRuns.AsNoTracking().Where(run => run.OrgId == orgId && run.FlowId == flowId && run.Status == AgentRunStatus.Running && run.NextStepAt == null).Select(run => run.Id).ToListAsync(ct);
            var flow = await db.AgentFlows.FirstOrDefaultAsync(f => f.OrgId == orgId && f.Id == flowId && f.DeletedAt == null, ct);
            if (flow is null || !AgentFlowRules.CanSee(flow, userId, reach))
                throw AgentErrors.FlowNotFound();
            if (!AgentFlowRules.CanEdit(flow, userId, reach))
                throw AgentErrors.NotYours();

            var (owner, wasActive) = (flow.OwnerUserId, flow.Status == AgentFlowStatus.Active);
            await change(flow, reach);

            // The flow works with the permissions of its owner: whoever changes it without being an administrator answers for it, so nobody writes a flow that does what they cannot.
            if (!reach.IsAdministrator && flow.OwnerUserId == owner && owner != userId)
                flow.OwnerUserId = userId;
            flow.UpdatedAt = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
            if (!wasActive && flow is { Status: AgentFlowStatus.Active, DeletedAt: null })
                await WakeAsync(asleep, ct);
            return flow.Id;
        }, ct);
        foreach (var runId in await db.AgentRuns.AsNoTracking().Where(run => asleep.Contains(run.Id) && run.NextStepAt != null).Select(run => run.Id).ToListAsync(ct))
            await starter.ScheduleAsync(orgId, runId, ct);
        return readBack ? await GetAsync(orgId, userId, flowId, ct) : null!;
    }

    // What a pause had stopped goes on from where it was.
    private async Task WakeAsync(IReadOnlyList<Guid> runIds, CancellationToken ct)
    {
        foreach (var run in await db.AgentRuns.Where(run => runIds.Contains(run.Id) && run.Status == AgentRunStatus.Running && run.NextStepAt == null).ToListAsync(ct))
        {
            run.NextStepAt = clock.GetUtcNow().UtcDateTime;
            run.StatusCode = null;
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task<Guid> InLockAsync(Guid orgId, Func<Task<Guid>> work, CancellationToken ct)
    {
        await using IDbContextTransaction? transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.AgentFlows, orgId.ToString("N")));
        try
        {
            await routineFlows.AlignAsync(orgId, ct);
            var id = await work();
            await routineFlows.AlignAsync(orgId, ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
            return id;
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    // The version is added, never rewritten: the runs under way finish with the one they were born with.
    private async Task AppendAsync(
        AgentFlow flow, AgentFlowDefinition written, string? reason, AgentVersionAuthor author, string userId, IReadOnlyList<AgentScriptDraft>? scripts, CancellationToken ct)
    {
        var definition = await routineLinks.NormalizeAsync(flow.OrgId, written, ct);
        var reasonText = reason?.Trim() ?? string.Empty;
        if (reasonText.Length > AgentFlowVersion.ReasonMaxLength)
            throw new DomainRuleException("agent_flow_reason_too_long", "AgentFlowReasonTooLong", AgentFlowVersion.ReasonMaxLength);

        var previous = flow.ActiveVersion == 0
            ? null
            : await db.AgentFlowVersions.Where(v => v.FlowId == flow.Id && v.Number == flow.ActiveVersion).Select(v => new { v.Id, v.DefinitionJson }).FirstOrDefaultAsync(ct);
        var previousId = previous?.Id;
        if (author != AgentVersionAuthor.System)
            definition = definition.WithWaysOf(previous is null ? null : AgentFlowDefinition.FromStored(previous.DefinitionJson));
        EnsureValid(definition);
        var version = new AgentFlowVersion
        {
            OrgId = flow.OrgId,
            FlowId = flow.Id,
            Number = flow.LastVersion + 1,
            Schema = definition.Schema,
            Goal = definition.Goal!.Text,
            DefinitionJson = definition.ToJson(),
            Author = author,
            AuthorUserId = userId,
            Reason = reasonText,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        db.AgentFlowVersions.Add(version);
        flow.LastVersion = flow.ActiveVersion = version.Number;

        var functions = definition.Steps.SelectMany(step => step.Tools).ToHashSet(StringComparer.Ordinal);
        foreach (var script in await ScriptsAsync(definition, scripts, previousId, ct))
        {
            script.OrgId = flow.OrgId;
            script.FlowVersionId = version.Id;
            script.CreatedAt = version.CreatedAt;
            db.AgentScripts.Add(script);
            functions.UnionWith(script.AllowedFunctions);
        }

        // Who changes a flow by hand does not choose the functions of the next release with it: those come with an update, tried and told.
        var pins = author == AgentVersionAuthor.Person && scripts is null && previousId is { } usedBy ? await AgentFunctionPins.OfAsync(db, flow.OrgId, usedBy, ct) : null;
        foreach (var descriptor in functions.Select(name => (pins?.TryGetValue(name, out var used) == true ? catalog.Find(name, used) : null) ?? catalog.Find(name)).OfType<IAgentTool>().Select(tool => tool.Descriptor))
        {
            db.AgentFlowDependencies.Add(new AgentFlowDependency
            {
                OrgId = flow.OrgId,
                FlowId = flow.Id,
                FlowVersionId = version.Id,
                FunctionName = descriptor.Name,
                FunctionVersion = descriptor.Version,
            });
        }

        await routineLinks.ApplyAsync(flow, definition, userId, activating: false, ct);
        await SyncTriggersAsync(flow, definition, ct);
    }

    // The code of a step comes from the Builder, or stays the one of the version before: a definition that names code nobody wrote is refused.
    private async Task<IReadOnlyList<AgentScript>> ScriptsAsync(AgentFlowDefinition definition, IReadOnlyList<AgentScriptDraft>? drafts, Guid? previousVersionId, CancellationToken ct)
    {
        var previous = previousVersionId is { } id ? await db.AgentScripts.AsNoTracking().Where(script => script.FlowVersionId == id).ToListAsync(ct) : [];
        var scripts = new List<AgentScript>();
        var problems = new List<AgentFlowProblem>();
        for (var i = 0; i < definition.Steps.Count; i++)
        {
            var step = definition.Steps[i];
            if (step.Kind != AgentStepKind.Script)
                continue;

            if (drafts?.FirstOrDefault(draft => draft.StepKey == step.Key) is { } written)
            {
                if (written.AllowedFunctions.Any(name => catalog.Find(name) is null)
                    || analyzers.LastOrDefault() is not { } analyzer
                    || !analyzer.Analyze(written.Code, written.AllowedFunctions).Ok)
                    problems.Add(new AgentFlowProblem("step.script_invalid", $"steps[{i}].script"));

                scripts.Add(new AgentScript
                {
                    StepKey = step.Key,
                    Code = written.Code,
                    Explanation = written.Explanation,
                    AllowedFunctions = [.. written.AllowedFunctions],
                    Hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(written.Code))),
                });
            }
            else if (previous.FirstOrDefault(script => script.StepKey == step.Key) is { } kept)
            {
                scripts.Add(new AgentScript { StepKey = kept.StepKey, Code = kept.Code, Explanation = kept.Explanation, AllowedFunctions = kept.AllowedFunctions, Hash = kept.Hash });
            }
            else
            {
                problems.Add(new AgentFlowProblem("step.script_unknown", $"steps[{i}].script"));
            }
        }

        return problems.Count == 0 ? scripts : throw AgentErrors.Invalid(problems);
    }

    private async Task SyncTriggersAsync(AgentFlow flow, AgentFlowDefinition definition, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var known = await db.AgentTriggers
            .Where(trigger => trigger.FlowId == flow.Id && (trigger.Kind == AgentTriggerKind.Event || trigger.Kind == AgentTriggerKind.Schedule))
            .ToListAsync(ct);
        var wanted = definition.Triggers
            .Where(trigger => trigger.Kind is AgentTriggerKind.Event or AgentTriggerKind.Schedule)
            .Select(trigger => new AgentTrigger
            {
                OrgId = flow.OrgId,
                FlowId = flow.Id,
                Kind = trigger.Kind,
                EventType = trigger.Event,
                OffsetHours = trigger.OffsetHours,
                Days = [.. trigger.Days.Order()],
                Time = AgentFlowDefinitionValidator.TryParseTime(trigger.Time, out var time) ? time : null,
                CreatedAt = now,
            })
            .ToList();
        foreach (var row in known)
        {
            var same = wanted.FindIndex(trigger => trigger.Kind == row.Kind && trigger.EventType == row.EventType && trigger.OffsetHours == row.OffsetHours
                                                   && trigger.Time == row.Time && trigger.Days.SequenceEqual(row.Days));
            if (same < 0)
                db.AgentTriggers.Remove(row);
            else
                wanted[same] = row;
        }

        foreach (var trigger in wanted)
        {
            // From now on: what was missed while the flow was off is not made up for.
            trigger.NextFireAt = trigger is { Kind: AgentTriggerKind.Schedule, Time: { } at } ? AgentSchedule.Next(trigger.Days, at, now) : null;
            if (db.Entry(trigger).State == EntityState.Detached)
                db.AgentTriggers.Add(trigger);
        }
    }

    private void EnsureValid(AgentFlowDefinition definition)
    {
        var problems = AgentFlowDefinitionValidator.Validate(definition, vocabulary.Current())
            .Concat(definition.Steps.Select((step, index) => (step, index))
                .Where(row => row.step is { Kind: AgentStepKind.Builtin, Target: not null } && !AgentBuiltinKeys.Steps.Contains(row.step.Target))
                .Select(row => new AgentFlowProblem("step.builtin_unknown", $"steps[{row.index}].target")))
            .ToList();
        if (problems.Count > 0)
            throw AgentErrors.Invalid(problems);
    }

    private async Task<AgentFlowDefinition> DefinitionAsync(AgentFlow flow, CancellationToken ct)
    {
        var json = await db.AgentFlowVersions.AsNoTracking().Where(v => v.FlowId == flow.Id && v.Number == flow.ActiveVersion).Select(v => v.DefinitionJson).FirstAsync(ct);
        return AgentFlowDefinition.FromStored(json) ?? new AgentFlowDefinition { Schema = 0 };
    }

    // The limit in force is the one of the flow, which a person can change by itself: another version moves it only when it is about the limit.
    private static void FollowAmount(AgentFlow flow, AgentFlowDefinition before, AgentFlowDefinition after)
    {
        if (after.Limits?.MaxAmount is { } amount && amount != before.Limits?.MaxAmount)
            flow.MaxAmount = amount;
    }

    private async Task RenameAsync(AgentFlow flow, string name, CancellationToken ct)
    {
        var clean = name?.Trim() ?? string.Empty;
        if (clean.Length is 0 or > AgentFlow.NameMaxLength)
            throw new DomainRuleException("agent_flow_name_invalid", "AgentFlowNameInvalid", AgentFlow.NameMaxLength);

        var normalized = AgentFlow.NormalizeName(clean);
        if (await db.AgentFlows.AnyAsync(f => f.OrgId == flow.OrgId && f.Id != flow.Id && f.NormalizedName == normalized && f.DeletedAt == null, ct))
            throw new DomainConflictException("agent_flow_name_taken", "AgentFlowNameTaken");

        flow.Name = clean;
        flow.NormalizedName = normalized;
    }

    private async Task<string> CopyNameAsync(Guid orgId, string name, CancellationToken ct)
    {
        var taken = (await db.AgentFlows.AsNoTracking().Where(f => f.OrgId == orgId && f.DeletedAt == null).Select(f => f.NormalizedName).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        for (var number = 2; ; number++)
        {
            var suffix = $" ({number})";
            var candidate = name[..Math.Min(name.Length, AgentFlow.NameMaxLength - suffix.Length)] + suffix;
            if (!taken.Contains(AgentFlow.NormalizeName(candidate)))
                return candidate;
        }
    }

    private async Task GiveAsync(AgentFlow flow, string ownerId, string userId, AgentReach reach, CancellationToken ct)
    {
        // Giving a flow to somebody makes it work with their permissions: only who may give permissions can do it. Taking it costs nothing.
        if (ownerId != userId && !reach.IsAdministrator)
            throw new DomainForbiddenException("agent_flow_owner_administrators_only", "AgentFlowOwnerAdministratorsOnly");

        if (await reaches.ReachAsync(flow.OrgId, ownerId, ct) is not { } next
            || !await access.CanAsync(flow.OrgId, ownerId, HostPermissions.AgentsWrite, null, ct)
            || (flow.PropertyIds is { } houses && !next.ReachesAll(houses)))
            throw new DomainRuleException("agent_flow_owner_invalid", "AgentFlowOwnerInvalid");

        flow.OwnerUserId = ownerId;
    }

    private async Task<Guid[]?> PropertiesOrThrowAsync(Guid orgId, IReadOnlyList<Guid>? propertyIds, AgentReach reach, CancellationToken ct)
    {
        if (propertyIds is null)
            return null;

        var ids = propertyIds.Distinct().Order().ToArray();
        if (ids.Length == 0 || !reach.ReachesAll(ids) || await db.Properties.CountAsync(p => p.OrgId == orgId && ids.Contains(p.Id), ct) != ids.Length)
            throw new DomainRuleException("agent_flow_properties_invalid", "AgentFlowPropertiesInvalid");
        return ids;
    }

    private async Task<AgentReach> ReachOrThrowAsync(Guid orgId, string userId, CancellationToken ct) =>
        await access.CanAsync(orgId, userId, HostPermissions.AgentsRead, null, ct) && await reaches.ReachAsync(orgId, userId, ct) is { } reach ? reach : throw AgentErrors.NoAccess();

    private async Task<AgentReach> WriterOrThrowAsync(Guid orgId, string userId, CancellationToken ct) =>
        await access.CanAsync(orgId, userId, HostPermissions.AgentsWrite, null, ct) && await reaches.ReachAsync(orgId, userId, ct) is { } reach ? reach : throw AgentErrors.NoAccess();

    private async Task<IReadOnlyList<AgentFlowView>> ViewsAsync(Guid orgId, string userId, AgentReach reach, IReadOnlyList<AgentFlow> flows, CancellationToken ct)
    {
        if (flows.Count == 0)
            return [];

        var ids = flows.Select(flow => flow.Id).ToList();
        var versions = await db.AgentFlowVersions.AsNoTracking()
            .Where(version => version.OrgId == orgId && db.AgentFlows.Any(flow => flow.Id == version.FlowId && ids.Contains(flow.Id) && flow.ActiveVersion == version.Number))
            .ToDictionaryAsync(version => version.FlowId, ct);
        var names = await AgentPeople.NamesAsync(db, flows.SelectMany(flow => new[] { flow.CreatedByUserId, flow.OwnerUserId }), ct);

        var since = clock.GetUtcNow().UtcDateTime.AddDays(-StatsDays);
        var today = clock.TodayInRomeAsDateOnly();
        var month = RomeCalendar.StartOfDayUtc(today.AddDays(1 - today.Day));
        var runs = await db.AgentRuns.AsNoTracking()
            .Where(run => run.OrgId == orgId && ids.Contains(run.FlowId) && !run.DryRun)
            .GroupBy(run => run.FlowId)
            .Select(group => new
            {
                FlowId = group.Key,
                Done = group.Count(run => run.Status == AgentRunStatus.Done && run.EndedAt >= since),
                Ended = group.Count(run => run.EndedAt >= since && (run.Status == AgentRunStatus.Done || run.Status == AgentRunStatus.Failed || run.Status == AgentRunStatus.HandedOver)),
                Active = group.Count(run => run.Status == AgentRunStatus.Running || run.Status == AgentRunStatus.Waiting || run.Status == AgentRunStatus.WaitingPerson),
                Tokens = group.Sum(run => run.EndedAt >= since && (run.Status == AgentRunStatus.Done || run.Status == AgentRunStatus.Failed || run.Status == AgentRunStatus.HandedOver) ? (long)run.TokensUsed : 0L),
                TokensThisMonth = group.Sum(run => run.StartedAt >= month ? (long)run.TokensUsed : 0L),
            })
            .ToDictionaryAsync(row => row.FlowId, ct);
        var asked = await db.AgentWaits.AsNoTracking()
            .Where(wait => wait.OrgId == orgId && wait.CreatedAt >= since && (wait.Kind == AgentWaitKind.Confirmation || wait.Kind == AgentWaitKind.Reply || wait.Kind == AgentWaitKind.PersonalAccess))
            .Join(db.AgentRuns.Where(run => ids.Contains(run.FlowId)), wait => wait.RunId, run => run.Id, (_, run) => new { run.FlowId, run.Id })
            .Distinct()
            .GroupBy(run => run.FlowId)
            .Select(group => new { FlowId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.FlowId, row => row.Count, ct);
        var byRoutines = reach.PropertyIds is null ? await routineRuns.StatsAsync(orgId, since, ct) : new Dictionary<Guid, AgentFlowStats>();
        var definitions = flows.ToDictionary(flow => flow.Id, flow => AgentFlowDefinition.FromStored(versions[flow.Id].DefinitionJson) ?? new AgentFlowDefinition { Schema = 0 });
        var starts = definitions.Values.Select(AgentRoutineStart.InheritedFrom).OfType<Guid>().Distinct().ToList();
        var routines = starts.Count == 0 ? [] : await db.Routines.AsNoTracking().Where(routine => routine.OrgId == orgId && starts.Contains(routine.Id)).ToDictionaryAsync(routine => routine.Id, ct);

        return flows.Select(flow =>
        {
            var version = versions[flow.Id];
            var definition = AgentRoutineStart.Fill(definitions[flow.Id], routines);
            if (definition.IsOnlyRoutine() && flow.RoutineId is { } routineId && routines.TryGetValue(routineId, out var routine))
            {
                // What the routine is for is written in the routine, and nowhere else.
                version.Goal = AgentRoutineFlows.GoalOf(routine);
                definition = definition with { Goal = new AgentFlowGoal { Text = version.Goal } };
            }

            var numbers = runs.GetValueOrDefault(flow.Id);
            var alone = byRoutines.GetValueOrDefault(flow.Id);
            return new AgentFlowView(
                flow,
                version,
                definition,
                AgentFlowRules.CanEdit(flow, userId, reach),
                new AgentFlowStats(
                    (numbers?.Done ?? 0) + (alone?.Done30Days ?? 0),
                    (numbers?.Ended ?? 0) + (alone?.Total30Days ?? 0),
                    asked.GetValueOrDefault(flow.Id),
                    (numbers?.Active ?? 0) + (alone?.Running ?? 0))
                {
                    TokensPerCase = numbers is { Ended: > 0 } ? (int)Math.Round((double)numbers.Tokens / numbers.Ended) : null,
                    TokensThisMonth = numbers?.TokensThisMonth ?? 0,
                },
                names);
        }).ToList();
    }

    // Without the engine of the routines a flow made of one of them does nothing, and has no page to open.
    private bool IsShown(AgentFlowView view) => !view.Definition.IsOnlyRoutine() || featureFlags.IsEnabled(FeatureFlags.Routines);

    private async Task<AgentFlowDetailView> DetailAsync(Guid orgId, string userId, AgentFlowView view, CancellationToken ct)
    {
        var flow = view.Flow;
        var versions = await db.AgentFlowVersions.AsNoTracking().Where(v => v.FlowId == flow.Id).OrderByDescending(v => v.Number).Take(MaxDetailVersions).ToListAsync(ct);
        var scripts = await db.AgentScripts.AsNoTracking().Where(script => script.OrgId == orgId && script.FlowVersionId == view.Version.Id).ToListAsync(ct);
        var keys = view.Definition.Steps.Where(step => step is { Kind: AgentStepKind.Webhook, Target: not null }).Select(step => step.Target!).Distinct().ToList();
        var targets = await db.AgentWebhookTargets.AsNoTracking()
            .Where(target => target.OrgId == orgId && target.RevokedAt == null && keys.Contains(target.Key))
            .ToDictionaryAsync(target => target.Key, ct);

        var statuses = new Dictionary<string, AgentRunStatus>(StringComparer.Ordinal);
        var active = await db.AgentRuns.AsNoTracking().Where(run => run.OrgId == orgId && run.FlowId == flow.Id).Where(AgentFlowRules.IsActive).OrderByDescending(run => run.StartedAt).Take(20).ToListAsync(ct);
        foreach (var run in active)
        {
            foreach (var (key, _) in (AgentJson.Read<AgentRunState>(run.StateJson)?.Steps ?? []).Where(step => step.Value.State == AgentStepState.Active))
                statuses.TryAdd(key, run.Status);
        }

        var functions = scripts.SelectMany(script => script.AllowedFunctions).Concat(view.Definition.Steps.SelectMany(step => step.Tools)).Distinct(StringComparer.Ordinal);
        var routine = flow.RoutineId is { } routineId ? await db.Routines.AsNoTracking().FirstOrDefaultAsync(r => r.OrgId == orgId && r.Id == routineId, ct) : null;
        var notice = await db.AgentFlowNotices.AsNoTracking()
            .Where(n => n.OrgId == orgId && n.FlowId == flow.Id && n.UserId == userId && n.SeenAt == null && (n.Status == AgentFlowNoticeStatus.Applied || n.FromVersion == flow.ActiveVersion))
            .OrderByDescending(n => n.CreatedAt).FirstOrDefaultAsync(ct);
        return new AgentFlowDetailView(
            versions, scripts, targets, statuses,
            functions.Select(name => catalog.Find(name)?.Descriptor).OfType<AgentToolDescriptor>().ToDictionary(tool => tool.Name, tool => tool.Effect, StringComparer.Ordinal),
            routine, notice)
        {
            Outdated = await OutdatedAsync(orgId, versions.Select(version => version.Number).ToList(), flow.Id, ct),
        };
    }

    // A version can come back only while the functions it was written with are still there.
    private async Task<IReadOnlySet<int>> OutdatedAsync(Guid orgId, IReadOnlyList<int> versions, Guid flowId, CancellationToken ct)
    {
        var used = await db.AgentFlowDependencies.AsNoTracking()
            .Where(dependency => dependency.OrgId == orgId && dependency.FlowId == flowId)
            .Join(db.AgentFlowVersions.Where(version => versions.Contains(version.Number)), dependency => dependency.FlowVersionId, version => version.Id,
                (dependency, version) => new { version.Number, dependency.FunctionName, dependency.FunctionVersion })
            .ToListAsync(ct);
        return used.Where(row => catalog.Find(row.FunctionName, row.FunctionVersion) is null).Select(row => row.Number).ToHashSet();
    }
}
