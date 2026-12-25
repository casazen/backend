using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Routines;

/// <summary>
/// The hand-over between a routine and the flow that works with it: who starts it, who switches it on and off, what comes back when the flow lets it go. Every method works
/// inside the transaction of the change to the flow, so an event sees the routine by itself or in the flow, and never both.
/// </summary>
public sealed class AgentRoutineLinks(AppDbContext db, IAgentAccess access, IAgentReachReader reaches, IRoutineManagementService routines)
{
    internal const string RoutinePermission = "property.write";
    internal const string PaymentPermission = "payment.write";

    public Task<AgentFlowDefinition> NormalizeAsync(Guid orgId, AgentFlowDefinition definition, CancellationToken ct) => AgentRoutineStart.StripAsync(db, orgId, definition, ct);

    /// <summary>Makes the routines follow the version now in force. A draft only names them: they go on by themselves until the flow starts.</summary>
    public async Task ApplyAsync(AgentFlow flow, AgentFlowDefinition definition, string userId, bool activating, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(definition);

        var wanted = await KnownAsync(flow.OrgId, definition, ct);
        var held = await db.Routines.Where(routine => routine.OrgId == flow.OrgId && routine.AgentFlowId == flow.Id).ToListAsync(ct);
        if (wanted.Count == 0 && held.Count == 0 && flow.RoutineId is null)
            return;

        await EnsureAllowedAsync(flow.OrgId, userId, wanted.Union(held).ToList(), ct);
        foreach (var routine in held.Where(routine => !wanted.Contains(routine)))
            Release(flow, routine);

        if (definition.IsOnlyRoutine())
        {
            if (flow.RoutineId != wanted[0].Id)
                throw BelongsToRoutine();

            wanted[0].AgentFlowId = null;
            flow.PropertyIds = null;
            await db.SaveChangesAsync(ct);
            return;
        }

        var running = activating || flow.Status is AgentFlowStatus.Active or AgentFlowStatus.Testing;
        if (running || held.Count > 0 || wanted.Any(routine => routine.Id == flow.RoutineId))
        {
            await TakeAsync(flow, wanted, userId, ct);
            await db.SaveChangesAsync(ct);
            await SwitchAsync(flow, running, ct);
        }
    }

    /// <summary>The routines of a flow go on and off with it.</summary>
    public async Task SwitchAsync(AgentFlow flow, bool on, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(flow);

        foreach (var routine in await OfAsync(flow, ct))
        {
            if (routine.Active != on)
                await routines.SetActiveAsync(flow.OrgId, routine.Id, on, ct);
        }
    }

    public async Task EnsureSwitchableAsync(AgentFlow flow, string userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(flow);

        if (await OfAsync(flow, ct) is { Count: > 0 } mine)
            await EnsureAllowedAsync(flow.OrgId, userId, mine, ct);
    }

    /// <summary>The name of a flow built around a routine is the name of the routine.</summary>
    public async Task RenameAsync(AgentFlow flow, string userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(flow);

        if (flow.RoutineId is not { } id)
            return;

        await EnsureSwitchableAsync(flow, userId, ct);
        await routines.UpdateAsync(flow.OrgId, id, new RoutineCommand(flow.Name, null, null, null, null, null, null), ct);
    }

    /// <summary>The trial of a flow built around a routine is the trial of the routine.</summary>
    public async Task FollowAutonomyAsync(AgentFlow flow, string userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(flow);

        var trial = flow.Autonomy == AgentAutonomy.TestOnly;
        if (flow.RoutineId is not { } id || await db.Routines.FirstOrDefaultAsync(routine => routine.OrgId == flow.OrgId && routine.Id == id, ct) is not { } own || own.TestMode == trial)
            return;

        await EnsureSwitchableAsync(flow, userId, ct);
        await routines.SetTestModeAsync(flow.OrgId, id, trial, ct);
    }

    /// <summary>The flow of a routine goes away with it. The ones it had taken from elsewhere come back by themselves, off.</summary>
    public async Task RemoveAsync(AgentFlow flow, string userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(flow);

        var mine = await OfAsync(flow, ct);
        if (mine.Count == 0)
            return;

        await EnsureAllowedAsync(flow.OrgId, userId, mine, ct);
        var own = flow.RoutineId;
        foreach (var routine in mine)
        {
            routine.AgentFlowId = null;
            routine.Active = false;
        }

        await db.SaveChangesAsync(ct);
        if (own is { } id)
            await routines.DeleteAsync(flow.OrgId, id, ct);
    }

    /// <summary>A copy of a routine, off, of who asks for it. The flow it gets is written by the service of the routines.</summary>
    public async Task<Guid> CopyAsync(Guid orgId, Guid routineId, string name, string userId, CancellationToken ct)
    {
        var routine = await db.Routines.AsNoTracking().FirstOrDefaultAsync(r => r.OrgId == orgId && r.Id == routineId, ct)
                      ?? throw new NotFoundException($"Routine {routineId} not found") { Code = RoutineCodes.NotFound, MessageKey = "RoutineNotFound" };
        await EnsureAllowedAsync(orgId, userId, [routine], ct);

        var actions = JsonSerializer.Deserialize<List<StoredAction>>(routine.ActionsJson, JsonSerializerOptions.Web) ?? [];
        var copy = await routines.CreateAsync(
            orgId,
            new RoutineCommand(
                name,
                routine.EventType.ToString(),
                JsonSerializer.Deserialize<JsonElement>(routine.EventConfig),
                JsonSerializer.Deserialize<JsonElement>(routine.ConditionJson),
                actions.Select(action => new RoutineActionInput(action.Type, action.Config)).ToList(),
                TestMode: false,
                Active: false,
                routine.AgentObjective,
                userId),
            ct);
        return copy.Id;
    }

    internal static DomainConflictException BelongsToRoutine() => new("agent_flow_belongs_to_routine", "AgentFlowBelongsToRoutine");

    private Task<List<Routine>> OfAsync(AgentFlow flow, CancellationToken ct) =>
        db.Routines.Where(routine => routine.OrgId == flow.OrgId && (routine.Id == flow.RoutineId || routine.AgentFlowId == flow.Id)).OrderBy(routine => routine.Id).ToListAsync(ct);

    private async Task<List<Routine>> KnownAsync(Guid orgId, AgentFlowDefinition definition, CancellationToken ct)
    {
        var ids = AgentRoutineStart.RoutinesOf(definition);
        var known = await db.Routines.Where(routine => routine.OrgId == orgId && ids.Contains(routine.Id)).ToListAsync(ct);
        for (var i = 0; i < definition.Steps.Count; i++)
        {
            var step = definition.Steps[i];
            if (step.Kind == AgentStepKind.Routine && known.All(routine => routine.Id != AgentRoutineStart.IdOf(step)))
                throw AgentErrors.Invalid([new AgentFlowProblem("step.routine_unknown", $"steps[{i}].routine")]);
        }

        return known;
    }

    private async Task TakeAsync(AgentFlow flow, IReadOnlyList<Routine> wanted, string userId, CancellationToken ct)
    {
        foreach (var routine in wanted.Where(routine => routine.AgentFlowId != flow.Id))
        {
            if (routine.AgentFlowId is { } other)
                throw new DomainConflictException("agent_routine_in_use", "AgentRoutineInUse", await db.AgentFlows.Where(f => f.Id == other).Select(f => f.Name).FirstOrDefaultAsync(ct) ?? string.Empty);

            if (routine.Id != flow.RoutineId
                && await db.AgentFlows.FirstOrDefaultAsync(f => f.OrgId == flow.OrgId && f.RoutineId == routine.Id && f.DeletedAt == null, ct) is { } own)
            {
                if (await reaches.ReachAsync(flow.OrgId, userId, ct) is not { } reach || !AgentFlowRules.CanEdit(own, userId, reach))
                    throw AgentErrors.NotYours();

                own.DeletedAt = own.UpdatedAt = flow.UpdatedAt;
                own.Status = AgentFlowStatus.Paused;
            }

            routine.AgentFlowId = flow.Id;
        }

        // The steps of the other kinds work with the permissions of the owner: a routine nobody signed gets one with its first new step.
        if (flow.OwnerUserId.Length == 0)
            flow.OwnerUserId = userId;
    }

    // A routine the flow lets go stays off: it would otherwise start to do by itself what it did only inside the flow.
    private static void Release(AgentFlow flow, Routine routine)
    {
        routine.AgentFlowId = null;
        routine.Active = false;
        if (flow.RoutineId == routine.Id)
            flow.RoutineId = null;
    }

    // A routine works on every house: a flow is not a way round the permission its own page asks for.
    private async Task EnsureAllowedAsync(Guid orgId, string userId, IReadOnlyList<Routine> touched, CancellationToken ct)
    {
        if (await reaches.ReachAsync(orgId, userId, ct) is not { PropertyIds: null }
            || !await access.CanAsync(orgId, userId, RoutinePermission, null, ct)
            || (touched.Any(MovesMoney) && !await access.CanAsync(orgId, userId, PaymentPermission, null, ct)))
            throw AgentErrors.NotYours();
    }

    internal static bool MovesMoney(Routine routine) =>
        RoutineAction.TryParseList(routine.ActionsJson, out var actions) && actions.Any(action => action.Type == RoutineActionType.ApplyStayChange);

    private sealed record StoredAction(string? Type, JsonElement? Config);
}
