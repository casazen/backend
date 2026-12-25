using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Routines;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Suggestions;

/// <summary>Whether CasaZen can do a repeated action, and whether it already does.</summary>
public sealed class AutomationCoverage(AppDbContext db, IAgentToolCatalog tools, IAgentAccess access, IFeatureFlags featureFlags)
{
    public async Task<AutomationCoverageOfOrg> LoadAsync(Guid orgId, string userId, CancellationToken ct)
    {
        var flows = await db.AgentFlows.AsNoTracking()
            .Where(flow => flow.OrgId == orgId && flow.Status == AgentFlowStatus.Active && flow.DeletedAt == null)
            .Join(db.AgentFlowVersions, flow => new { flow.Id, Number = flow.ActiveVersion }, version => new { Id = version.FlowId, version.Number }, (flow, version) => new { Flow = flow, version.DefinitionJson })
            .ToListAsync(ct);
        var flowIds = flows.ConvertAll(row => row.Flow.Id);
        var triggers = await db.AgentTriggers.AsNoTracking().Where(trigger => trigger.OrgId == orgId && flowIds.Contains(trigger.FlowId) && trigger.RevokedAt == null).ToListAsync(ct);
        var routines = featureFlags.IsEnabled(FeatureFlags.Routines)
            ? await db.Routines.AsNoTracking().Where(routine => routine.OrgId == orgId && routine.Active && !routine.TestMode).Select(routine => new { routine.Id, routine.EventType, routine.ActionsJson }).ToListAsync(ct)
            : [];

        // A flow built around a routine starts with it: that start is written in the routine only.
        AgentTrigger[] StartsOf(Guid flowId, AgentFlowDefinition? definition) =>
            definition is not null && AgentRoutineStart.InheritedFrom(definition) is { } id && routines.FirstOrDefault(routine => routine.Id == id) is { } root
                ? [new AgentTrigger { OrgId = orgId, FlowId = flowId, Kind = AgentTriggerKind.Event, EventType = AgentVocabulary.NameOf(root.EventType) }]
                : [.. triggers.Where(trigger => trigger.FlowId == flowId)];

        var writers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools.All.Where(tool => tool.Effect != AgentToolEffect.Read && (tool.FeatureFlag is null || featureFlags.IsOn(tool.FeatureFlag))))
        {
            if (await access.CanAsync(orgId, userId, tool.Permission, null, ct))
                writers.Add(tool.Name);
        }

        return new AutomationCoverageOfOrg(
            writers,
            [
                .. flows.Select(row => (row.Flow, Definition: AgentFlowDefinition.FromStored(row.DefinitionJson))).Select(row => new CoveringFlow(
                    row.Flow.PropertyIds,
                    [.. (row.Definition?.Steps ?? []).SelectMany(step => step.Tools).Distinct(StringComparer.Ordinal)],
                    StartsOf(row.Flow.Id, row.Definition))),
            ],
            [
                .. routines.Select(routine => new CoveringRoutine(
                    routine.EventType,
                    RoutineAction.TryParseList(routine.ActionsJson, out var actions) ? [.. actions.Select(action => action.Type)] : [])),
            ],
            featureFlags);
    }
}

public sealed record CoveringFlow(Guid[]? PropertyIds, IReadOnlyList<string> Tools, IReadOnlyList<AgentTrigger> Triggers);

public sealed record CoveringRoutine(RoutineEventType Event, IReadOnlyList<RoutineActionType> Actions);

/// <param name="WriteTools">The tools this person could use, that change something.</param>
public sealed record AutomationCoverageOfOrg(IReadOnlySet<string> WriteTools, IReadOnlyList<CoveringFlow> Flows, IReadOnlyList<CoveringRoutine> Routines, IFeatureFlags FeatureFlags)
{
    private static readonly HashSet<string> ArrivalEvents = Names(
        RoutineEventType.BeforeCheckin, RoutineEventType.CheckinOccurred, RoutineEventType.AfterCheckin, RoutineEventType.OnlineCheckinCompleted);

    private static readonly HashSet<string> DepartureEvents = Names(RoutineEventType.BeforeCheckout, RoutineEventType.CheckoutOccurred, RoutineEventType.AfterCheckout);

    /// <summary>There is a tool or a routine that can do it, and this person has the permission to use it.</summary>
    public bool CanDo(OperatorActionKind kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        return WriteTools.Any(kind.DoesTheSame) || (FeatureFlags.IsEnabled(Core.Features.FeatureFlags.Routines) && kind.RoutineActions.Any(action => RoutineActionCatalog.IsAvailable(action, FeatureFlags)));
    }

    /// <summary>An active flow or routine already does it. In doubt it counts as done: a proposal for something that already works is worse than none.</summary>
    public bool Covers(OperatorActionKind kind, Guid? propertyId, string? moment)
    {
        ArgumentNullException.ThrowIfNull(kind);

        // A flow starts for many reasons and writes to guests about many things: a message is the same only if it leaves at the same point of the stay.
        var sameMoment = kind.Code == OperatorActionCodes.MessageSend;
        return Flows.Any(flow =>
                   (flow.PropertyIds is null || (propertyId is { } house && flow.PropertyIds.Contains(house)))
                   && flow.Tools.Any(kind.DoesTheSame)
                   && flow.Triggers.Any(trigger => trigger.Kind == AgentTriggerKind.Schedule || (trigger is { Kind: AgentTriggerKind.Event, EventType: { } name } && (!sameMoment || IsNear(name, moment)))))
               || Routines.Any(routine => routine.Actions.Any(kind.RoutineActions.Contains) && (!sameMoment || IsNear(Camel(routine.Event), moment)));
    }

    private static bool IsNear(string eventName, string? moment) => moment switch
    {
        null => true,
        _ when moment.StartsWith("arrival", StringComparison.Ordinal) => ArrivalEvents.Contains(eventName),
        _ when moment.StartsWith("departure", StringComparison.Ordinal) => DepartureEvents.Contains(eventName),
        _ => ArrivalEvents.Contains(eventName) || DepartureEvents.Contains(eventName),
    };

    private static HashSet<string> Names(params RoutineEventType[] events) => events.Select(Camel).ToHashSet(StringComparer.Ordinal);

    private static string Camel(RoutineEventType name)
    {
        var text = name.ToString();
        return char.ToLowerInvariant(text[0]) + text[1..];
    }
}
