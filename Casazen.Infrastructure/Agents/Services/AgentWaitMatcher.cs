using Casazen.Core.Agents.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Agents.Events;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services;

internal static class AgentWaitMatcher
{
    private const int MaxEvents = 200;

    // The answer can be faster than the save of the wait: a supplier that accepts by itself does it while the step is still running.
    public static async Task<bool> AlreadyCameAsync(AppDbContext db, AgentRun run, AgentWait wait, DateTime since, CancellationToken ct)
    {
        if (wait.EventType is null || !Enum.TryParse<DomainEventType>(wait.EventType, out var type))
            return false;

        var events = await db.OutboxEvents.AsNoTracking()
            .Where(e => e.OrgId == run.OrgId && e.EventType == type && e.OccurredAt >= since)
            .OrderByDescending(e => e.OccurredAt)
            .Take(MaxEvents)
            .Select(e => new { e.EntityId, e.PayloadJson })
            .ToListAsync(ct);
        return events.Any(e => AgentEventFacts.Of(type, e.EntityId, e.PayloadJson).Ends(wait, run));
    }
}
