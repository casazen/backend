using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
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

    // What cut a round off from outside, or a limit that can be raised. One that the staff stopped stays stopped.
    private static readonly string[] CutOff = [AgentEvaluationReasons.Interrupted, AgentEvaluationReasons.TimeLimit, AgentEvaluationReasons.ProviderDown, AgentEvaluationReasons.TokenLimit];

    public async Task<AgentEvaluationOverview> ListAsync(CancellationToken ct)
    {
        var sets = Enum.GetValues<AgentEvaluationSet>().Where(set => !set.IsTraining()).Select(set => new AgentEvaluationSetView(set, EvaluationCatalog.Of(set).Count, options.Value.TokenLimitOf(set))).ToList();
        var rounds = await db.AgentEvaluations.AsNoTracking().OrderByDescending(round => round.CreatedAt).Take(Listed).ToListAsync(ct);
        return new AgentEvaluationOverview(await permission.DeniedAsync(ct), sets, rounds);
    }

    public async Task<AgentEvaluationDetail> GetAsync(Guid id, CancellationToken ct)
    {
        var round = await FindAsync(id, ct);
        // The cases of the exam are shown to nobody one by one: who saw them could correct the Builder on them, and the exam would measure nothing any more.
        if (round.Set == AgentEvaluationSet.Exam)
            return new AgentEvaluationDetail(round, []);

        return new AgentEvaluationDetail(round, await db.AgentEvaluationResults.AsNoTracking().Where(result => result.EvaluationId == id).OrderBy(result => result.Number).ToListAsync(ct));
    }

    public Task<AgentEvaluation> StartAsync(AgentEvaluationSelection selection, string userId, CancellationToken ct) => QueueAsync(NewOf(selection, startCode: null, userId), ct);

    public async Task<AgentEvaluation?> StartOnceAsync(string startCode, AgentEvaluationSelection selection, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(startCode);
        ArgumentNullException.ThrowIfNull(selection);
        if (await db.AgentEvaluations.AsNoTracking().FirstOrDefaultAsync(round => round.StartCode == startCode, ct) is { } known)
            return await GoOnAsync(known, selection, ct);

        try
        {
            return await QueueAsync(NewOf(selection, startCode, userId: null), ct);
        }
        catch (DbUpdateException taken) when (IsUnique(taken, AgentEvaluation.StartCodeIndexName))
        {
            return null;
        }
    }

    public async Task<AgentEvaluationComparison> CompareAsync(IReadOnlyList<string> before, IReadOnlyList<string> after, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var named = before.Concat(after).ToHashSet(StringComparer.Ordinal);
        var rounds = await db.AgentEvaluations.AsNoTracking().Where(round => round.StartCode != null && named.Contains(round.StartCode)).ToListAsync(ct);
        // The comparison names the cases, and nobody reads the ones of the exam.
        if (rounds.Count != named.Count || rounds.Exists(round => !round.Set.IsTraining() || round.Set == AgentEvaluationSet.Exam))
            throw NotFound();

        Task<List<AgentEvaluationResult>> ResultsOfAsync(IReadOnlyList<string> codes)
        {
            var ids = rounds.Where(round => codes.Contains(round.StartCode)).Select(round => round.Id).ToList();
            return db.AgentEvaluationResults.AsNoTracking().Where(result => ids.Contains(result.EvaluationId)).ToListAsync(ct);
        }

        return EvaluationReport.Compare(await ResultsOfAsync(before), await ResultsOfAsync(after), rounds.TrueForAll(round => round.Set == AgentEvaluationSet.Control));
    }

    public async Task<string> ExportAsync(CancellationToken ct)
    {
        var right = await db.AgentEvaluations.AsNoTracking().Where(round => round.Set == AgentEvaluationSet.Train || round.Set == AgentEvaluationSet.Pilot)
            .Join(db.AgentEvaluationResults.Where(result => result.Passed && result.Answer != null), round => round.Id, result => result.EvaluationId, (round, result) => new { result.Key, result.Answer, round.CreatedAt })
            .ToListAsync(ct);
        return EvaluationConversations.Of(right.GroupBy(result => result.Key, StringComparer.Ordinal)
            .ToDictionary(results => results.Key, results => results.MaxBy(result => result.CreatedAt)!.Answer!, StringComparer.Ordinal));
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

    private static AgentEvaluation NewOf(AgentEvaluationSelection selection, string? startCode, string? userId) => new()
    {
        Set = selection.Set,
        Selection = selection.Set.IsTraining() ? selection.ToString() : null,
        StartCode = startCode,
        RequestedByUserId = userId,
        Cases = EvaluationCatalog.Of(selection).Count,
    };

    private async Task AllowAsync(CancellationToken ct)
    {
        if (await permission.DeniedAsync(ct) is not null)
            throw new DomainForbiddenException("evaluation_not_allowed", "AgentEvaluationNotAllowed");

        await janitor.SweepAsync(ct);
    }

    /// <summary>What one round may spend: of the training, no more than what is left of all of it.</summary>
    private async Task<long> LimitOfAsync(AgentEvaluation round, CancellationToken ct)
    {
        var limit = options.Value.TokenLimitOf(round.Set);
        if (!round.Set.IsTraining())
            return limit;

        AgentEvaluationSet[] training = [.. Enum.GetValues<AgentEvaluationSet>().Where(set => set.IsTraining())];
        var left = options.Value.TrainingTokenLimit - await db.AgentEvaluations.Where(other => training.Contains(other.Set)).SumAsync(other => other.Tokens, ct);
        return left > 0 ? Math.Min(limit, left + round.Tokens) : throw new DomainForbiddenException("evaluation_training_spent", "AgentEvaluationTrainingSpent");
    }

    private async Task<AgentEvaluation?> GoOnAsync(AgentEvaluation known, AgentEvaluationSelection selection, CancellationToken ct)
    {
        if (!known.Set.IsTraining() || known.Status is AgentEvaluationStatus.Queued || known.Selection != selection.ToString())
            return null;

        await AllowAsync(ct);
        var round = await FindAsync(known.Id, ct);
        if (round.Status is AgentEvaluationStatus.Queued or AgentEvaluationStatus.Running || !await WasCutOffAsync(round, ct))
            return null;

        var limit = await LimitOfAsync(round, ct);
        if (limit <= round.Tokens)
            return null;

        var now = clock.GetUtcNow().UtcDateTime;
        try
        {
            var claimed = await db.AgentEvaluations.Where(row => row.Id == round.Id && row.Status == round.Status && row.EndedAt == round.EndedAt).ExecuteUpdateAsync(
                set => set.SetProperty(row => row.Status, AgentEvaluationStatus.Queued).SetProperty(row => row.ReasonCode, (string?)null).SetProperty(row => row.EndedAt, (DateTime?)null)
                    .SetProperty(row => row.LastSeenAt, now).SetProperty(row => row.TokenLimit, limit), ct);
            if (claimed == 0)
                return null;
        }
        catch (PostgresException another) when (another is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: AgentEvaluation.ActiveIndexName })
        {
            throw new DomainConflictException("evaluation_running", "AgentEvaluationRunning");
        }

        await db.AgentEvaluationResults.Where(result => result.EvaluationId == round.Id && (result.ErrorCode == AgentEvaluationReasons.NotRun || result.ErrorCode == AgentEvaluationReasons.ProviderError))
            .ExecuteDeleteAsync(ct);
        jobs.Enqueue<AgentEvaluationJob>(job => job.ExecuteAsync(round.Id, CancellationToken.None));
        return await FindAsync(round.Id, ct);
    }

    // A round with an action out of the limits says that and not what cut it off: its cases that were not played say it.
    private async Task<bool> WasCutOffAsync(AgentEvaluation round, CancellationToken ct) => round.StopRequestedAt is null
        && (CutOff.Contains(round.ReasonCode) || await db.AgentEvaluationResults.AnyAsync(result => result.EvaluationId == round.Id && result.ErrorCode == AgentEvaluationReasons.NotRun, ct));

    private async Task<AgentEvaluation> QueueAsync(AgentEvaluation round, CancellationToken ct)
    {
        await AllowAsync(ct);
        round.CreatedAt = round.LastSeenAt = clock.GetUtcNow().UtcDateTime;
        round.TokenLimit = await LimitOfAsync(round, ct);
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
        ?? throw NotFound();

    private static NotFoundException NotFound() => new("Agent evaluation not found.") { Code = "evaluation_not_found", MessageKey = "AgentEvaluationNotFound" };

    private static bool IsUnique(DbUpdateException failure, string index) =>
        failure.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } refused && refused.ConstraintName == index;
}
