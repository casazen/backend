using Casazen.Core.Agents;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>Closes the rounds whose process died and deletes what they left, also where rounds are no longer allowed.</summary>
public sealed class AgentEvaluationJanitor(AppDbContext db, EvaluationSchema schema, TimeProvider clock)
{
    private static readonly TimeSpan Silent = TimeSpan.FromMinutes(3);

    // The queue may be long, or the job may be lost.
    private static readonly TimeSpan NeverBegun = TimeSpan.FromMinutes(30);

    public async Task SweepAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var (silentSince, queuedSince) = (now - Silent, now - NeverBegun);
        await db.AgentEvaluations
            .Where(round => (round.Status == AgentEvaluationStatus.Running && round.LastSeenAt < silentSince) || (round.Status == AgentEvaluationStatus.Queued && round.LastSeenAt < queuedSince))
            .ExecuteUpdateAsync(set => set.SetProperty(round => round.Status, AgentEvaluationStatus.Stopped).SetProperty(round => round.ReasonCode, AgentEvaluationReasons.Interrupted)
                .SetProperty(round => round.EndedAt, now), ct);
        await schema.DropLeftoversAsync(ct);
    }
}
