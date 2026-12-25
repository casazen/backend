using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services.Routines;

public sealed class AgentRoutineFlows(AppDbContext db, IAgentReachReader reaches, IFeatureFlags featureFlags, TimeProvider clock, ILogger<AgentRoutineFlows> logger) : IAgentRoutineFlows
{
    public const string StepKey = "routine";

    private bool Enabled => featureFlags.IsOn(FeatureFlags.AgentEngine) && featureFlags.IsEnabled(FeatureFlags.Routines);

    public async Task EnsureAsync(Guid orgId, CancellationToken ct)
    {
        if (!Enabled)
            return;

        // Looked at on copies nobody saves: in the ordinary case there is nothing to write, and no lock is taken.
        var routines = await db.Routines.AsNoTracking().Where(r => r.OrgId == orgId).ToListAsync(ct);
        var flows = await FlowsOf(orgId, routines).AsNoTracking().ToListAsync(ct);
        if (routines.All(routine => routine.AgentFlowId is not null || OwnOf(flows, routine) is not null) && !Follow(routines, flows, AgentAutonomy.Ask, new Names()).Any())
            return;

        await FollowAsync(orgId, null, () => Task.FromResult(true), ct);
    }

    public async Task<T> FollowAsync<T>(Guid orgId, string? userId, Func<Task<T>> change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);

        if (!Enabled)
            return await change();

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.AgentFlows, orgId.ToString("N")));
        try
        {
            // The routines that have no flow yet are nobody's: put in line before the change, they do not take the name of who makes it.
            if (userId is not null)
                await AlignAsync(orgId, null, ct);

            var result = await change();
            await AlignAsync(orgId, userId, ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
            return result;
        }
        catch when (transaction is not null)
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    public Task AlignAsync(Guid orgId, CancellationToken ct) => Enabled ? AlignAsync(orgId, null, ct) : Task.CompletedTask;

    public async Task LeaveAsync(Routine routine, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(routine);

        var now = clock.GetUtcNow().UtcDateTime;
        var own = await db.AgentFlows.FirstOrDefaultAsync(flow => flow.OrgId == routine.OrgId && flow.RoutineId == routine.Id && flow.DeletedAt == null, ct);
        var holder = routine.AgentFlowId is { } holderId ? await db.AgentFlows.FirstOrDefaultAsync(flow => flow.OrgId == routine.OrgId && flow.Id == holderId && flow.DeletedAt == null, ct) : null;
        if (holder is not null)
        {
            if (Enabled)
                throw new DomainConflictException("agent_routine_in_use", "AgentRoutineInUse", holder.Name);

            holder.Status = AgentFlowStatus.NeedsAttention;
            holder.AttentionCode = AgentRoutineReasons.Missing;
            holder.UpdatedAt = now;
        }
        else if (own is not null)
        {
            own.DeletedAt = own.UpdatedAt = now;
            own.Status = AgentFlowStatus.Paused;
        }
    }

    public async Task EnsureEditableAsync(Guid orgId, string userId, Guid routineId, CancellationToken ct)
    {
        if (!Enabled || await reaches.ReachAsync(orgId, userId, ct) is { IsAdministrator: true })
            return;

        await EnsureAsync(orgId, ct);
        var flow = await db.AgentFlows.AsNoTracking()
            .FirstOrDefaultAsync(f => f.OrgId == orgId && f.DeletedAt == null
                                      && (f.RoutineId == routineId || db.Routines.Any(r => r.OrgId == orgId && r.Id == routineId && r.AgentFlowId == f.Id)), ct);

        // A routine that does not exist is told by the service that looks for it.
        if (flow is not null && flow.CreatedByUserId != userId && flow.OwnerUserId != userId)
            throw AgentErrors.NotYours();
    }

    private async Task AlignAsync(Guid orgId, string? userId, CancellationToken ct)
    {
        var routines = await db.Routines.Where(r => r.OrgId == orgId).OrderBy(r => r.Name).ThenBy(r => r.Id).ToListAsync(ct);
        if (routines.Count == 0)
            return;

        var flows = await FlowsOf(orgId, routines).ToListAsync(ct);
        var names = new Names((await db.AgentFlows.AsNoTracking().Where(f => f.OrgId == orgId && f.DeletedAt == null).Select(f => new { f.Id, f.NormalizedName }).ToListAsync(ct))
            .ToDictionary(row => row.Id, row => row.NormalizedName));
        var autonomy = await db.AgentOrgSettings.AsNoTracking().Where(s => s.OrgId == orgId).Select(s => (AgentAutonomy?)s.DefaultAutonomy).FirstOrDefaultAsync(ct) ?? AgentAutonomy.Ask;
        if (autonomy == AgentAutonomy.TestOnly)
            autonomy = AgentAutonomy.Ask;

        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var routine in routines.Where(routine => routine.AgentFlowId is null && OwnOf(flows, routine) is null))
            flows.Add(await GiveFlowAsync(routine, userId, autonomy, names, now, ct));

        foreach (var flow in Follow(routines, flows, autonomy, names))
        {
            flow.UpdatedAt = now;
            if (flow.Status == AgentFlowStatus.Active)
                await ThawAsync(flow, now, ct);
        }

        await db.SaveChangesAsync(ct);
    }

    private IQueryable<AgentFlow> FlowsOf(Guid orgId, IReadOnlyList<Routine> routines)
    {
        var holders = routines.Select(routine => routine.AgentFlowId).OfType<Guid>().Distinct().ToList();
        return db.AgentFlows.Where(flow => flow.OrgId == orgId && flow.DeletedAt == null && (flow.RoutineId != null || holders.Contains(flow.Id)));
    }

    private static AgentFlow? OwnOf(IEnumerable<AgentFlow> flows, Routine routine) => flows.FirstOrDefault(flow => flow.RoutineId == routine.Id && flow.DeletedAt is null);

    // A routine that comes back from another flow finds the flow it had, with its number and its history.
    private async Task<AgentFlow> GiveFlowAsync(Routine routine, string? userId, AgentAutonomy autonomy, Names names, DateTime now, CancellationToken ct)
    {
        var before = await db.AgentFlows.Where(f => f.OrgId == routine.OrgId && f.RoutineId == routine.Id && f.DeletedAt != null).OrderByDescending(f => f.UpdatedAt).FirstOrDefaultAsync(ct);
        if (before is not null)
        {
            before.DeletedAt = null;
            before.UpdatedAt = now;
            before.Name = names.For(before.Id, routine.Name);
            before.NormalizedName = AgentFlow.NormalizeName(before.Name);
            return before;
        }

        var flow = new AgentFlow
        {
            OrgId = routine.OrgId,
            RoutineId = routine.Id,
            Autonomy = autonomy,
            CreatedByUserId = userId ?? string.Empty,
            OwnerUserId = userId ?? string.Empty,
            ActiveVersion = 1,
            LastVersion = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        flow.Name = names.For(flow.Id, routine.Name);
        flow.NormalizedName = AgentFlow.NormalizeName(flow.Name);
        var definition = DefinitionOf(routine);
        db.AgentFlows.Add(flow);
        db.AgentFlowVersions.Add(new AgentFlowVersion
        {
            OrgId = flow.OrgId,
            FlowId = flow.Id,
            Number = 1,
            Schema = definition.Schema,
            Goal = definition.Goal!.Text,
            DefinitionJson = definition.ToJson(),
            Author = AgentVersionAuthor.System,
            CreatedAt = now,
        });
        logger.LogInformation("Routine {RoutineId} of org {OrgId} has its agent flow {FlowId}", routine.Id, routine.OrgId, flow.Id);
        return flow;
    }

    public static AgentFlowDefinition DefinitionOf(Routine routine) => new()
    {
        Goal = new AgentFlowGoal { Text = GoalOf(routine) },
        Steps = [new AgentFlowStep { Key = StepKey, Kind = AgentStepKind.Routine, Routine = routine.Id.ToString("D") }],
        Limits = new AgentFlowLimits(),
    };

    public static string GoalOf(Routine routine) =>
        Shorten(string.IsNullOrWhiteSpace(routine.AgentObjective) ? routine.Name : routine.AgentObjective, AgentFlowDefinitionValidator.MaxGoalLength);

    // The flows that were not in line, put in line.
    private static IEnumerable<AgentFlow> Follow(IReadOnlyList<Routine> routines, IReadOnlyList<AgentFlow> flows, AgentAutonomy autonomy, Names names)
    {
        foreach (var flow in flows.Where(flow => flow.DeletedAt is null))
        {
            var own = flow.RoutineId is { } id ? routines.FirstOrDefault(routine => routine.Id == id) : null;
            var held = routines.Where(routine => routine.AgentFlowId == flow.Id).ToList();
            var before = (flow.Name, flow.Status, flow.Autonomy, flow.AttentionCode);
            if (own is not null)
            {
                if (!Names.Fits(flow.Name, own.Name))
                {
                    flow.Name = names.For(flow.Id, own.Name);
                    flow.NormalizedName = AgentFlow.NormalizeName(flow.Name);
                }

                if (own.TestMode != (flow.Autonomy == AgentAutonomy.TestOnly))
                    flow.Autonomy = own.TestMode ? AgentAutonomy.TestOnly : autonomy;
            }

            if (own is not null && own.AgentFlowId is null)
                flow.Status = !own.Active ? AgentFlowStatus.Paused : own.TestMode ? AgentFlowStatus.Testing : AgentFlowStatus.Active;
            else if (held.Count > 0 && flow.Status is AgentFlowStatus.Active or AgentFlowStatus.Paused or AgentFlowStatus.Testing)
                flow.Status = held.All(routine => routine.Active) ? AgentFlowStatus.Active : AgentFlowStatus.Paused;

            if (flow.Status is AgentFlowStatus.Active or AgentFlowStatus.Testing)
                flow.AttentionCode = null;
            if (before != (flow.Name, flow.Status, flow.Autonomy, flow.AttentionCode))
                yield return flow;
        }
    }

    // The runs a pause had stopped go on: the sweep finds them by their hour.
    private async Task ThawAsync(AgentFlow flow, DateTime now, CancellationToken ct)
    {
        foreach (var run in await db.AgentRuns.Where(run => run.OrgId == flow.OrgId && run.FlowId == flow.Id && run.Status == AgentRunStatus.Running && run.NextStepAt == null).ToListAsync(ct))
        {
            run.NextStepAt = now;
            run.StatusCode = null;
        }
    }

    private static string Shorten(string text, int length)
    {
        var clean = text.Trim();
        if (clean.Length <= length)
            return clean;

        // Half a character of two units is not text for the database.
        return clean[..(char.IsHighSurrogate(clean[length - 1]) ? length - 1 : length)].TrimEnd();
    }

    /// <summary>The names in use, so that two routines with the same name, or one and a flow, are told apart by a number.</summary>
    private sealed class Names(Dictionary<Guid, string>? taken = null)
    {
        private readonly Dictionary<Guid, string> _taken = taken ?? [];

        public static bool Fits(string flowName, string routineName)
        {
            if (flowName == Shorten(routineName, AgentFlow.NameMaxLength))
                return true;

            var open = flowName.LastIndexOf(" (", StringComparison.Ordinal);
            return open > 0 && flowName.EndsWith(')') && int.TryParse(flowName.AsSpan(open + 2, flowName.Length - open - 3), out _)
                   && flowName[..open] == Shorten(routineName, AgentFlow.NameMaxLength - (flowName.Length - open));
        }

        public string For(Guid flowId, string routineName)
        {
            var name = Shorten(routineName, AgentFlow.NameMaxLength);
            for (var number = 2; _taken.Any(row => row.Key != flowId && row.Value == AgentFlow.NormalizeName(name)); number++)
            {
                var suffix = $" ({number})";
                name = Shorten(routineName, AgentFlow.NameMaxLength - suffix.Length) + suffix;
            }

            _taken[flowId] = AgentFlow.NormalizeName(name);
            return name;
        }
    }
}
