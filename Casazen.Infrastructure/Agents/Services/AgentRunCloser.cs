using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>Ends a run from outside a step: a person takes it over or stops it, or its flow is removed.</summary>
public sealed class AgentRunCloser(AppDbContext db, IAgentQuestions questions, IAgentRealtimePublisher realtime, TimeProvider clock)
{
    private const int MaxAttempts = 3;

    /// <summary>False when the run was over already.</summary>
    public async Task<bool> CloseAsync(Guid orgId, Guid runId, AgentRunStatus status, string code, string? takenOverBy, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var run = await db.AgentRuns.FirstOrDefaultAsync(r => r.OrgId == orgId && r.Id == runId, ct);
            if (run is not { IsActive: true })
                return false;

            var now = clock.GetUtcNow().UtcDateTime;
            var open = await db.AgentWaits.FirstOrDefaultAsync(w => w.RunId == runId && w.ResolvedAt == null, ct);
            if (open is not null)
            {
                open.ResolvedAt = now;
                open.ResolutionCode = code;
            }

            run.Status = status;
            run.StatusCode = code;
            run.TakenOverByUserId = takenOverBy;
            run.WithPerson |= takenOverBy is not null;
            run.EndedAt = now;
            run.NextStepAt = null;
            AgentTelemetry.EndStretch(run);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxAttempts)
            {
                // The engine saved a step in the meantime: the person still wants it stopped, on the new state.
                db.Entry(run).State = EntityState.Detached;
                if (open is not null)
                    db.Entry(open).State = EntityState.Detached;
                continue;
            }

            AgentMetrics.RunEnded(run);
            if (open is not null)
                await questions.WithdrawAsync(orgId, open.Id, ct);
            await realtime.RunChangedAsync(orgId, runId, run.FlowId, run.PropertyId, status, ct);
            return true;
        }
    }
}
