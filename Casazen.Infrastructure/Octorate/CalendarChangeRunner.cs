using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Octorate;

/// <summary>
/// <see cref="ICalendarChangeRunner"/> (E08/F05/US02/T02, NF-36, D7): runs the calendar changes that are due, follows what the channel manager accepted until
/// it confirms it, and sends again what failed when the host asks. The state of a chunk is never claimed beyond what the channel manager said.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Due.</b> The processes <c>Queued</c>, <c>Sending</c>, <c>Sent</c> or <c>PartiallySent</c> (its accepted chunks are still followed) whose <c>NextAttemptAt</c> is reached, oldest first, <see cref="BatchSize"/> in a run
/// and <see cref="PerOrgBatch"/> for each org, one org at a time: the quota of an org is the org's, so one that is nearly used makes its own processes wait and holds
/// no other org back. One process that fails does not stop the others; the failures are raised together at the end, so the job shows red.</item>
/// <item><b>Confirmed only when the process says so.</b> <c>GET /rest/v1/calendar/process/{id}</c> (documented only in Postman, D7): <c>NEW</c> and <c>NOT_PROCESSED</c> leave the
/// chunk accepted, <c>ERROR</c> fails it with <c>octorate_channel_error</c>, and it is confirmed only when the process and every date show a status of
/// <c>Octorate:Calendar:ProcessSuccessStatuses</c> (none is documented, so it is empty until the sandbox shows them: nothing is confirmed; an unknown, absent or interim status
/// confirms nothing); a process that is wholly confirmed is asked once more ten minutes later, so an error that shows up after the confirmation stays visible. A 404 or any answer that is a refusal means the endpoint is not
/// there for this process: the chunk stays accepted, nothing is claimed and it is not asked again. A chunk whose ids were not all kept is never confirmed (only failed
/// by an error it shows). The chunks are followed for <see cref="CalendarPushRules.ConfirmationWindow"/> after the first call.</item>
/// <item><b>Logs</b> carry ids, counts and codes.</item>
/// </list>
/// </remarks>
public sealed class CalendarChangeRunner(
    AppDbContext db,
    ICalendarPushService push,
    IOctorateApiClient client,
    IOctorateOrgScope orgScope,
    IFeatureFlags featureFlags,
    IOptions<OctorateCalendarOptions> options,
    TimeProvider timeProvider,
    ILogger<CalendarChangeRunner> logger,
    IBackgroundJobClient? jobs = null) : ICalendarChangeRunner
{
    public const int BatchSize = 30;

    public const int PerOrgBatch = 10;

    public const int MaxReadsPerPass = 25;

    private DateTime UtcNow => timeProvider.GetUtcNow().UtcDateTime;

    /// <summary>
    /// What one run may still read for one org: at most <see cref="MaxReadsPerPass"/>, and never past the quota of the channel manager less the reserve of the push
    /// (<c>Octorate:Calendar:QuotaReserve</c>), read once for the pass.
    /// </summary>
    private sealed class FollowBudget
    {
        public int Remaining { get; set; } = MaxReadsPerPass;

        public bool QuotaRead { get; set; }
    }

    public async Task<int> RunDueAsync(CancellationToken cancellationToken = default)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.OctorateConnector))
            return 0;

        var now = UtcNow;
        var due = await db.CalendarChangeProcesses
            .AsNoTracking()
            .Where(p => (p.State == CalendarChangeState.Queued
                         || p.State == CalendarChangeState.Sending
                         || p.State == CalendarChangeState.Sent
                         || p.State == CalendarChangeState.PartiallySent
                         || p.State == CalendarChangeState.Confirmed)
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
            var budget = new FollowBudget();
            foreach (var item in org.Take(PerOrgBatch))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await push.RunAsync(item.Id, cancellationToken);
                    await FollowAsync(item.Id, budget, cancellationToken);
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

    private async Task LimitToQuotaAsync(FollowBudget budget, CancellationToken ct)
    {
        if (budget.QuotaRead)
            return;

        budget.QuotaRead = true;
        try
        {
            var quota = await client.GetConfigurationAsync(ct);
            if (quota is { QuotaLimit: { } limit, QuotaStatus: { } used })
                budget.Remaining = Math.Min(budget.Remaining, Math.Max(0, limit - options.Value.Reserve - used));
        }
        catch (OctorateException ex)
        {
            budget.Remaining = 0;
            logger.LogInformation("The quota of the channel manager cannot be read now ({Code}): the follow-up of the calendar changes waits", ex.Code);
        }
    }

    private async Task FollowAsync(Guid processId, FollowBudget budget, CancellationToken ct)
    {
        var process = await db.CalendarChangeProcesses.FirstOrDefaultAsync(p => p.Id == processId, ct);
        if (process is null)
            return;

        var orgId = process.OrgId;
        var chunks = await db.CalendarChangeChunks.Where(c => c.ProcessId == processId && c.OrgId == orgId).ToListAsync(ct);
        var recheck = process.State == CalendarChangeState.Confirmed;

        // Each chunk is followed for ConfirmationWindow after ITS own last call (the first call of the process for a chunk that has none), not after the first call of the
        // process: a chunk sent late (a quota that made the process wait, a retry hours after the first call) has its own window, and a chunk whose window is over is not asked
        // any more: it stays accepted by the channel manager.
        var now = UtcNow;
        bool InWindow(CalendarChangeChunk c) => now - (c.LastAttemptAt ?? process.StartedAt ?? process.CreatedAt) < CalendarPushRules.ConfirmationWindow;
        var accepted = chunks
            .Where(c => (c.State == CalendarChunkState.Accepted && InWindow(c)) || (recheck && c.State == CalendarChunkState.Confirmed))
            .ToList();
        if (accepted.Count == 0)
        {
            if (chunks.Any(c => c.State == CalendarChunkState.Accepted) && !chunks.Any(c => c.State == CalendarChunkState.Pending))
            {
                process.NextAttemptAt = null;
                await db.SaveChangesAsync(ct);
            }

            return;
        }

        var successStatuses = options.Value.SuccessStatuses;
        var stop = false;
        var transient = false;
        var quotaWait = false;
        var changed = false;
        var confirmedNow = false;
        var propertyIds = accepted.Select(c => c.PropertyId).Distinct().ToArray();
        var accommodations = await db.OctorateListingMappings.AsNoTracking()
            .Where(m => m.OrgId == orgId && m.Status == OctorateMappingStatus.Confirmed && m.PropertyId != null && propertyIds.Contains(m.PropertyId.Value))
            .Select(m => new { PropertyId = m.PropertyId!.Value, m.OctorateAccommodationId })
            .ToListAsync(ct);
        var accommodationOf = accommodations.GroupBy(m => m.PropertyId).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single().OctorateAccommodationId);
        using (orgScope.Use(orgId))
        {
            await LimitToQuotaAsync(budget, ct);
            foreach (var chunk in accepted)
            {
                if (stop)
                    break;

                var (ids, complete) = CalendarPushRules.ParseProcessIds(chunk.OctorateProcessId);
                var verdicts = new List<CalendarProcessVerdict>();
                foreach (var id in ids)
                {
                    if (budget.Remaining <= 0)
                    {
                        transient = true;
                        stop = true;
                        quotaWait = true;
                        break;
                    }

                    budget.Remaining--;
                    try
                    {
                        using var address = accommodationOf.TryGetValue(chunk.PropertyId, out var accommodation)
                            ? orgScope.UseAccommodation(accommodation) : null;
                        verdicts.Add(CalendarPushRules.VerdictOf(await client.GetCalendarProcessAsync(id, ct), successStatuses));
                    }
                    catch (OctorateException ex) when (ex is OctorateRateLimitException or OctorateServerException)
                    {
                        transient = true;
                        stop = true;
                        quotaWait |= ex is OctorateRateLimitException { QuotaExhausted: true };
                        logger.LogInformation("Calendar change {ProcessId}: the process of a chunk cannot be read now ({Code})", processId, ex.Code);
                        break;
                    }
                    catch (OctorateException ex)
                    {
                        stop = true;
                        logger.LogInformation("Calendar change {ProcessId}: the channel manager gives no state of the process ({Code})", processId, ex.Code);
                        break;
                    }
                }

                if (stop && verdicts.Count < ids.Count && !verdicts.Contains(CalendarProcessVerdict.Error))
                    continue;

                if (verdicts.Contains(CalendarProcessVerdict.Error))
                {
                    chunk.State = CalendarChunkState.Failed;
                    chunk.ErrorCode = CalendarPushErrorCodes.ChannelError;
                    chunk.UpdatedAt = UtcNow;
                    changed = true;
                }
                else if (chunk.State == CalendarChunkState.Accepted
                         && complete
                         && ids.Count > 0
                         && verdicts.Count == ids.Count
                         && verdicts.All(v => v == CalendarProcessVerdict.Confirmed))
                {
                    chunk.State = CalendarChunkState.Confirmed;
                    chunk.UpdatedAt = UtcNow;
                    changed = true;
                    confirmedNow = true;
                }
            }
        }

        var states = chunks.Select(c => c.State).ToList();
        process.State = CalendarPushRules.Derive(states);
        process.FinishedAt = CalendarPushRules.IsSettled(states) ? process.FinishedAt ?? now : null;
        if (process.State is CalendarChangeState.Failed or CalendarChangeState.PartiallySent)
        {
            process.ErrorCode = chunks.Where(c => c.State == CalendarChunkState.Failed).OrderBy(c => c.FromDate).Select(c => c.ErrorCode).FirstOrDefault();
        }
        else if (!states.Contains(CalendarChunkState.Pending))
        {
            process.ErrorCode = null;
        }

        // While something is still to send the push sets the next attempt; what is only accepted is asked again for a while, unless the
        // endpoint is not there, and then the chunks stay accepted without being asked.
        if (!states.Contains(CalendarChunkState.Pending))
        {
            var followed = chunks.Any(c => c.State == CalendarChunkState.Accepted && InWindow(c));
            process.NextAttemptAt = states.Contains(CalendarChunkState.Accepted)
                ? (transient || !stop) && followed
                    ? now + (quotaWait ? CalendarPushRules.QuotaRetryAfter : CalendarPushRules.ConfirmationEvery)
                    : null
                : confirmedNow && process.State == CalendarChangeState.Confirmed
                    ? now + CalendarPushRules.ConfirmedRecheckAfter
                    : null;
        }

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Calendar change {ProcessId} followed: state {State}, {Changed}", processId, process.State, changed ? "chunks settled" : "no chunk settled");
    }
}
