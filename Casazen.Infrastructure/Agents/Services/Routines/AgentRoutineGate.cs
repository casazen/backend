using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Routines.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Events;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Routines;

public sealed class AgentRoutineGate(AppDbContext db, IAgentRunStarter starter, IFeatureFlags featureFlags) : IRoutineFlowGate
{
    public async Task<RoutineStart> StartOfAsync(Routine routine, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(routine);

        if (!featureFlags.IsOn(FeatureFlags.AgentEngine) || await HolderAsync(routine, cancellationToken) is not { } flow)
            return RoutineStart.ByItself;

        var json = await db.AgentFlowVersions.AsNoTracking().Where(v => v.FlowId == flow.Id && v.Number == flow.ActiveVersion).Select(v => v.DefinitionJson).FirstOrDefaultAsync(cancellationToken);
        return json is not null && AgentFlowDefinition.FromStored(json) is { } definition && AgentRoutineStart.InheritedFrom(definition) == routine.Id
            ? RoutineStart.WithItsFlow
            : RoutineStart.OnlyInsideFlow;
    }

    public async Task<bool> StartFlowAsync(Routine routine, string eventId, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(routine);
        ArgumentNullException.ThrowIfNull(payload);

        if (await HolderAsync(routine, cancellationToken) is not { } flow)
            return false;

        var known = Guid.TryParse(eventId, out var outboxId);
        if (known)
        {
            var from = await db.OutboxEvents.AsNoTracking().Where(e => e.Id == outboxId).Select(e => e.AgentRunId).FirstOrDefaultAsync(cancellationToken);
            if ((await AgentEventAncestry.FlowsBeforeAsync(db, from, cancellationToken)).Contains(flow.Id))
                return true;
        }

        if (SubjectOf(payload) is { } subject)
        {
            var key = known ? AgentEventAncestry.TriggerKeyOf(outboxId) : $"routine:{eventId}";
            var start = await starter.StartAsync(new AgentRunRequest(routine.OrgId, flow.Id, subject, AgentTriggerKind.Event, key), cancellationToken);
            switch (start.Outcome)
            {
                case AgentRunStartOutcome.Started or AgentRunStartOutcome.AlreadyStarted:
                    return true;
                case AgentRunStartOutcome.NotAvailable:
                    // The flow is stopped, or does not work on this house. If meanwhile it gave the routine back, the event is the routine's again.
                    await db.Entry(routine).ReloadAsync(cancellationToken);
                    return routine.AgentFlowId is not null;
            }
        }

        // The flow is already busy on this case, or the event is about no case: only the routine can answer it. A flow in trial answers nothing for real.
        return flow.Autonomy == AgentAutonomy.TestOnly;
    }

    private async Task<AgentFlow?> HolderAsync(Routine routine, CancellationToken cancellationToken) =>
        routine.AgentFlowId is { } id
            ? await db.AgentFlows.AsNoTracking().FirstOrDefaultAsync(flow => flow.OrgId == routine.OrgId && flow.Id == id && flow.DeletedAt == null, cancellationToken)
            : null;

    private static AgentSubject? SubjectOf(IReadOnlyDictionary<string, object?> payload) =>
        RoutinePayload.TryGetId(payload, "bookingId", out var booking) ? new AgentSubject(AgentSubjectTypes.Booking, booking)
        : RoutinePayload.TryGetId(payload, "serviceRequestId", out var request) ? new AgentSubject(AgentSubjectTypes.ServiceRequest, request)
        : RoutinePayload.TryGetId(payload, "propertyId", out var property) ? new AgentSubject(AgentSubjectTypes.Property, property)
        : null;
}
