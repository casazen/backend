using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Octorate;

/// <summary>
/// <see cref="ICalendarChangeRunner"/>: runs the calendar changes that are due and sends again what failed when the host asks.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Due.</b> The processes whose <c>NextAttemptAt</c> is reached, oldest first, <see cref="BatchSize"/> in a run and <see cref="PerOrgBatch"/> for each org, one org at a
/// time: the quota of an org is the org's, so one that is nearly used makes its own processes wait and holds no other org back. One process that fails does not stop the
/// others; the failures are raised together at the end, so the job shows red.</item>
/// <item><b>Accepted is final.</b> Octorate considers a write done when it accepts the <c>calendar/bulk</c> call (its answer of 2026-12-08): the process it starts is not
/// followed, because the endpoint that reads it is not part of the documented API. What reached the channel manager is checked by reading the calendar back.</item>
/// </list>
/// </remarks>
public sealed class CalendarChangeRunner(
    AppDbContext db,
    ICalendarPushService push,
    IFeatureFlags featureFlags,
    TimeProvider timeProvider,
    ILogger<CalendarChangeRunner> logger,
    IBackgroundJobClient? jobs = null) : ICalendarChangeRunner
{
    public const int BatchSize = 30;

    public const int PerOrgBatch = 10;

    private DateTime UtcNow => timeProvider.GetUtcNow().UtcDateTime;

    public async Task<int> RunDueAsync(CancellationToken cancellationToken = default)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.OctorateConnector))
            return 0;

        var now = UtcNow;
        var due = await db.CalendarChangeProcesses
            .AsNoTracking()
            .Where(p => (p.State == CalendarChangeState.Queued || p.State == CalendarChangeState.Sending)
                        && p.NextAttemptAt != null
                        && p.NextAttemptAt <= now)
            .OrderBy(p => p.NextAttemptAt)
            .ThenBy(p => p.CreatedAt)
            .Select(p => new { p.Id, p.OrgId })
            .Take(BatchSize)
            .ToListAsync(cancellationToken);

        var ran = 0;
        var failures = new List<Exception>();
        foreach (var org in due.GroupBy(p => p.OrgId))
        {
            foreach (var item in org.Take(PerOrgBatch))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await push.RunAsync(item.Id, cancellationToken);
                    ran++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Calendar change {ProcessId} of org {OrgId} could not be run", item.Id, item.OrgId);
                    failures.Add(ex);
                }
            }
        }

        if (failures.Count > 0)
            throw new AggregateException($"{failures.Count} calendar change(s) could not be run", failures);

        return ran;
    }

    public async Task<CalendarChangeState> RetryAsync(Guid processId, CancellationToken cancellationToken = default)
    {
        var process = await db.CalendarChangeProcesses.FirstOrDefaultAsync(p => p.Id == processId, cancellationToken)
            ?? throw new NotFoundException("Calendar change not found")
            {
                Code = CalendarPushErrorCodes.NotFound,
                MessageKey = CalendarPushErrorCodes.NotFoundMessageKey,
            };
        if (process.State is not (CalendarChangeState.Failed or CalendarChangeState.PartiallySent))
            throw new DomainConflictException(CalendarPushErrorCodes.NotRetryable, CalendarPushErrorCodes.NotRetryableMessageKey);

        var now = UtcNow;
        var chunks = await db.CalendarChangeChunks
            .Where(c => c.ProcessId == processId && c.OrgId == process.OrgId)
            .ToListAsync(cancellationToken);
        foreach (var chunk in chunks.Where(c => c.State == CalendarChunkState.Failed))
        {
            chunk.State = CalendarChunkState.Pending;
            chunk.Attempts = 0;
            chunk.ErrorCode = null;
            chunk.UpdatedAt = now;
        }

        process.State = CalendarPushRules.Derive(chunks.Select(c => c.State));
        process.ErrorCode = null;
        process.FinishedAt = null;
        process.NextAttemptAt = now;
        await db.SaveChangesAsync(cancellationToken);

        jobs?.Enqueue<CalendarChangeProcessJob>(job => job.RunAsync(processId, CancellationToken.None));
        logger.LogInformation("Calendar change {ProcessId} asked again: state {State}", processId, process.State);
        return process.State;
    }
}
