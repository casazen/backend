using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Events;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Routines;

/// <summary>
/// The start a flow takes from the routine it is built around. It is not written in the definition: the routine is the only place where it is chosen, and who changes it there
/// changes it here too. A flow that starts only on request says so with a trigger of that kind.
/// </summary>
internal static class AgentRoutineStart
{
    public static AgentFlowStep? RootOf(AgentFlowDefinition definition) => definition.Steps.FirstOrDefault(step => step.Kind == AgentStepKind.Routine && step.After.Count == 0);

    public static Guid? InheritedFrom(AgentFlowDefinition definition) =>
        definition.Triggers.Count == 0 && RootOf(definition) is { } root ? IdOf(root) : null;

    public static Guid? IdOf(AgentFlowStep step) => Guid.TryParse(step.Routine, out var id) ? id : null;

    public static IReadOnlyList<Guid> RoutinesOf(AgentFlowDefinition definition) =>
        definition.Steps.Where(step => step.Kind == AgentStepKind.Routine).Select(IdOf).OfType<Guid>().Distinct().ToList();

    public static AgentFlowTrigger TriggerOf(Routine routine) => new()
    {
        Kind = AgentTriggerKind.Event,
        Event = AgentVocabulary.NameOf(routine.EventType),
        OffsetHours = TimeTrigger.StayKinds.ContainsKey(routine.EventType) ? TimeTrigger.OffsetHours(routine.EventConfig) : null,
    };

    /// <summary>The definition with the start of its routine filled in, for who shows it or decides on it. Never the one to save.</summary>
    public static AgentFlowDefinition Fill(AgentFlowDefinition definition, IReadOnlyDictionary<Guid, Routine> routines) =>
        InheritedFrom(definition) is { } id && routines.TryGetValue(id, out var routine) ? definition with { Triggers = [TriggerOf(routine)] } : definition;

    public static async Task<AgentFlowDefinition> FillAsync(AppDbContext db, Guid orgId, AgentFlowDefinition definition, CancellationToken ct) =>
        InheritedFrom(definition) is { } id && await db.Routines.AsNoTracking().FirstOrDefaultAsync(r => r.OrgId == orgId && r.Id == id, ct) is { } routine
            ? definition with { Triggers = [TriggerOf(routine)] }
            : definition;

    public static async Task<IReadOnlyList<RoutineAction>> ActionsAsync(AppDbContext db, Guid orgId, AgentFlowDefinition definition, CancellationToken ct)
    {
        var ids = RoutinesOf(definition);
        if (ids.Count == 0)
            return [];

        var lists = await db.Routines.AsNoTracking().Where(r => r.OrgId == orgId && ids.Contains(r.Id)).Select(r => r.ActionsJson).ToListAsync(ct);
        return [.. lists.SelectMany(json => RoutineAction.TryParseList(json, out var actions) ? actions : [])];
    }

    public static async Task<TimeSpan> WaitsAsync(AppDbContext db, Guid orgId, AgentFlowDefinition definition, CancellationToken ct) =>
        (await ActionsAsync(db, orgId, definition, ct))
            .Where(action => action.Type == RoutineActionType.Wait)
            .Aggregate(TimeSpan.Zero, (sum, action) => sum + (RoutineActionRules.WaitDelay(action) ?? TimeSpan.Zero));

    /// <summary>What <see cref="Fill"/> added, or somebody wrote equal to it, goes away again: the page sends back the definition as it read it.</summary>
    public static async Task<AgentFlowDefinition> StripAsync(AppDbContext db, Guid orgId, AgentFlowDefinition definition, CancellationToken ct)
    {
        if (definition.Triggers is not [{ Kind: AgentTriggerKind.Event } only] || RootOf(definition) is not { } root || IdOf(root) is not { } id
            || await db.Routines.AsNoTracking().FirstOrDefaultAsync(r => r.OrgId == orgId && r.Id == id, ct) is not { } routine)
            return definition;

        var own = TriggerOf(routine);
        return own.Event == only.Event && own.OffsetHours == only.OffsetHours ? definition with { Triggers = [] } : definition;
    }
}
