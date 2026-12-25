using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Events;

/// <summary>Where an event comes from, among the flows. A that starts B that starts A again would never end.</summary>
internal static class AgentEventAncestry
{
    private const int MaxAncestors = 10;
    private const string TriggerPrefix = "event:";

    public static string TriggerKeyOf(Guid eventId) => $"{TriggerPrefix}{eventId:N}";

    public static Guid? EventOf(string triggerKey) =>
        triggerKey.StartsWith(TriggerPrefix, StringComparison.Ordinal) && Guid.TryParseExact(triggerKey.AsSpan(TriggerPrefix.Length), "N", out var id) ? id : null;

    public static async Task<HashSet<Guid>> FlowsBeforeAsync(AppDbContext db, Guid? runId, CancellationToken ct)
    {
        var flows = new HashSet<Guid>();
        for (var depth = 0; runId is { } id && depth < MaxAncestors; depth++)
        {
            var run = await db.AgentRuns.AsNoTracking().Where(r => r.Id == id).Select(r => new { r.FlowId, r.TriggerKey }).FirstOrDefaultAsync(ct);
            if (run is null)
                break;

            flows.Add(run.FlowId);
            runId = EventOf(run.TriggerKey) is { } eventId
                ? await db.OutboxEvents.AsNoTracking().Where(e => e.Id == eventId).Select(e => e.AgentRunId).FirstOrDefaultAsync(ct)
                : null;
        }

        return flows;
    }
}
