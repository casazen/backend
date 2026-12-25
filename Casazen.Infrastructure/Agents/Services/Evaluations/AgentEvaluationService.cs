using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Data;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

public sealed class AgentEvaluationService(
    AppDbContext db, AgentEvaluationPermission permission, AgentEvaluationJanitor janitor, IBackgroundJobClient jobs, IOptions<AgentEvaluationOptions> options, TimeProvider clock)
    : IAgentEvaluationService
{
    private const int Listed = 50;

    public async Task<AgentEvaluationOverview> ListAsync(CancellationToken ct)
    {
        var sets = Enum.GetValues<AgentEvaluationSet>().Select(set => new AgentEvaluationSetView(set, EvaluationCatalog.Of(set).Count, options.Value.TokenLimitOf(set))).ToList();
        var rounds = await db.AgentEvaluations.AsNoTracking().OrderByDescending(round => round.CreatedAt).Take(Listed).ToListAsync(ct);
        return new AgentEvaluationOverview(await permission.DeniedAsync(ct), sets, rounds);
    }

    public async Task<AgentEvaluationDetail> GetAsync(Guid id, CancellationToken ct)
    {
        var round = await FindAsync(id, ct);
        return new AgentEvaluationDetail(round, await db.AgentEvaluationResults.AsNoTracking().Where(result => result.EvaluationId == id).OrderBy(result => result.Number).ToListAsync(ct));
    }

    public Task<AgentEvaluation> StartAsync(AgentEvaluationSet set, string userId, CancellationToken ct) => QueueAsync(new AgentEvaluation { Set = set, RequestedByUserId = userId }, ct);

    public async Task<AgentEvaluation?> StartOnceAsync(string startCode, AgentEvaluationSet set, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(startCode);
        if (await db.AgentEvaluations.AnyAsync(round => round.StartCode == startCode, ct))
            return null;

        try
        {
            return await QueueAsync(new AgentEvaluation { Set = set, StartCode = startCode }, ct);
        }
        catch (DbUpdateException taken) when (IsUnique(taken, AgentEvaluation.StartCodeIndexName))
        {
            return null;
        }
    }

    public async Task<AgentEvaluation> StopAsync(Guid id, CancellationToken ct)
    {
        await FindAsync(id, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        // Nobody has begun it: it ends here. One that is being played ends by itself, as soon as who plays it looks.
        await db.AgentEvaluations.Where(round => round.Id == id && round.Status == AgentEvaluationStatus.Queued)
            .ExecuteUpdateAsync(set => set.SetProperty(round => round.Status, AgentEvaluationStatus.Stopped).SetProperty(round => round.ReasonCode, AgentEvaluationReasons.StoppedByStaff)
                .SetProperty(round => round.StopRequestedAt, now).SetProperty(round => round.EndedAt, now), ct);
        await db.AgentEvaluations.Where(round => round.Id == id && round.Status == AgentEvaluationStatus.Running && round.StopRequestedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(round => round.StopRequestedAt, now), ct);
        return await FindAsync(id, ct);
    }

    private async Task<AgentEvaluation> QueueAsync(AgentEvaluation round, CancellationToken ct)
    {
        if (await permission.DeniedAsync(ct) is not null)
            throw new DomainForbiddenException("evaluation_not_allowed", "AgentEvaluationNotAllowed");

        await janitor.SweepAsync(ct);
        round.CreatedAt = round.LastSeenAt = clock.GetUtcNow().UtcDateTime;
        round.TokenLimit = options.Value.TokenLimitOf(round.Set);
        round.Cases = EvaluationCatalog.Of(round.Set).Count;
        db.AgentEvaluations.Add(round);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException another)
        {
            db.Entry(round).State = EntityState.Detached;
            if (IsUnique(another, AgentEvaluation.ActiveIndexName))
                throw new DomainConflictException("evaluation_running", "AgentEvaluationRunning");
            throw;
        }

        jobs.Enqueue<AgentEvaluationJob>(job => job.ExecuteAsync(round.Id, CancellationToken.None));
        return round;
    }

    private async Task<AgentEvaluation> FindAsync(Guid id, CancellationToken ct) => await db.AgentEvaluations.AsNoTracking().FirstOrDefaultAsync(round => round.Id == id, ct)
        ?? throw new NotFoundException("Agent evaluation not found.") { Code = "evaluation_not_found", MessageKey = "AgentEvaluationNotFound" };

    private static bool IsUnique(DbUpdateException failure, string index) =>
        failure.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } refused && refused.ConstraintName == index;
}
