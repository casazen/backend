using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Events;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Events;

/// <summary>An event wakes the runs that wait for it, makes the others on the same case look again, and opens the flows that start with it. Delivered twice it does the same.</summary>
public sealed class AgentEventHandler(AppDbContext db, IAgentQuestions questions, IAgentRunStarter starter, IFeatureFlags featureFlags) : IEventHandler<DomainEvent>
{
    public static string TriggerKeyOf(Guid eventId) => AgentEventAncestry.TriggerKeyOf(eventId);

    public async Task HandleAsync(DomainEvent domainEvent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        if (!featureFlags.IsOn(FeatureFlags.AgentEngine))
            return;

        var facts = AgentEventFacts.Of(domainEvent.Type, domainEvent.EntityId, domainEvent.PayloadJson);
        await WakeAsync(domainEvent, facts, ct);
        await StartAsync(domainEvent, facts, ct);
    }

    private async Task WakeAsync(DomainEvent domainEvent, AgentEventFacts facts, CancellationToken ct)
    {
        var open = await db.AgentWaits.AsNoTracking()
            .Where(wait => wait.OrgId == domainEvent.OrgId && wait.ResolvedAt == null)
            .Join(db.AgentRuns.AsNoTracking(), wait => wait.RunId, run => run.Id, (wait, run) => new { Wait = wait, Run = run })
            .ToListAsync(ct);
        foreach (var (wait, run) in open.Select(row => (row.Wait, row.Run)))
        {
            // What the run did itself is no news for a wait that takes any event.
            var own = wait.EventType is null && domainEvent.AgentRunId == run.Id;
            if (wait.Kind == AgentWaitKind.Event && !own && facts.Ends(wait, run))
                await questions.WakeAsync(run.OrgId, wait.Id, AgentAnswerOptions.Event, null, ct);
            else if (!own && facts.IsAbout(run))
                await starter.ScheduleAsync(run.OrgId, run.Id, ct);
        }
    }

    private async Task StartAsync(DomainEvent domainEvent, AgentEventFacts facts, CancellationToken ct)
    {
        if (facts.Start is not { } start || facts.Subject() is not { } subject)
            return;

        var flowIds = await db.AgentTriggers.AsNoTracking()
            .Where(trigger => trigger.OrgId == domainEvent.OrgId && trigger.Kind == AgentTriggerKind.Event && trigger.RevokedAt == null
                              && trigger.EventType == start && trigger.OffsetHours == facts.OffsetHours)
            .Join(db.AgentFlows.Where(flow => flow.Status == AgentFlowStatus.Active && flow.DeletedAt == null), trigger => trigger.FlowId, flow => flow.Id, (_, flow) => flow.Id)
            .Distinct()
            .ToListAsync(ct);
        if (flowIds.Count == 0)
            return;

        var ancestors = await AgentEventAncestry.FlowsBeforeAsync(db, domainEvent.AgentRunId, ct);
        foreach (var flowId in flowIds.Where(id => !ancestors.Contains(id)).Order())
            await starter.StartAsync(new AgentRunRequest(domainEvent.OrgId, flowId, subject, AgentTriggerKind.Event, TriggerKeyOf(domainEvent.Id)), ct);
    }
}
