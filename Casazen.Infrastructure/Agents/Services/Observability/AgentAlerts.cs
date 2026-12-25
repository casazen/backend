using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Casazen.Infrastructure.Agents.Services.Observability;

/// <summary>Opens one alert for each problem, tells the platform staff once, and closes it when the problem is gone.</summary>
public sealed class AgentAlerts(
    AppDbContext db, AgentHealthQueries queries, IPushNotificationService notifications, IFeatureFlags featureFlags, IOptions<AgentObservabilityOptions> options, TimeProvider clock,
    ILogger<AgentAlerts> logger)
{
    private const int HistoryDays = 7;

    public async Task CheckAsync(int stuck, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var limits = options.Value.Alerts;
        await SetAsync(AgentAlertKind.ProviderDown, await ProviderErrorsAsync(now, limits, ct), now, ct);
        await SetAsync(AgentAlertKind.Failures, await FailuresAsync(now, limits, ct), now, ct);

        // With the engine off nothing moves, on purpose.
        await SetAsync(AgentAlertKind.Stuck, featureFlags.IsOn(FeatureFlags.AgentEngine) && stuck >= limits.StuckRuns ? stuck : 0, now, ct);
        await SetAsync(AgentAlertKind.Tokens, await TokensAsync(now, limits, ct), now, ct);
        await SetAsync(AgentAlertKind.OutOfLimits, await queries.Violations(now.AddHours(-limits.OutOfLimitsHours)).CountAsync(ct), now, ct);
    }

    private async Task<int> ProviderErrorsAsync(DateTime now, AgentAlertOptions limits, CancellationToken ct)
    {
        var codes = AgentRunResults.ProviderErrorCodes;
        var calls = await queries.Calls(now.AddMinutes(-limits.ProviderWindowMinutes))
            .Where(call => call.Kind == AgentCallKind.Model)
            .GroupBy(call => call.ReasonCode != null && codes.Contains(call.ReasonCode))
            .Select(group => new { Failed = group.Key, Count = group.Count() })
            .ToListAsync(ct);
        var errors = calls.Where(call => call.Failed).Sum(call => call.Count);
        var total = calls.Sum(call => call.Count);
        return total >= limits.ProviderMinCalls && errors >= total * limits.ProviderErrorRatio ? errors : 0;
    }

    private async Task<int> FailuresAsync(DateTime now, AgentAlertOptions limits, CancellationToken ct)
    {
        var from = now.AddMinutes(-limits.FailureWindowMinutes);
        var codes = AgentRunResults.TechnicalCodes;
        var ended = await queries.Runs
            .Where(run => run.EndedAt >= from)
            .GroupBy(run => run.Status == AgentRunStatus.Failed || (run.Status == AgentRunStatus.HandedOver && codes.Contains(run.StatusCode!)))
            .Select(group => new { Failed = group.Key, Count = group.Count() })
            .ToListAsync(ct);
        var failed = ended.Where(run => run.Failed).Sum(run => run.Count);
        var total = ended.Sum(run => run.Count);
        return total >= limits.FailureMinRuns && failed >= total * limits.FailureRatio ? failed : 0;
    }

    // The count of this alert is in thousands of tokens: the row counts things, and a token is too small a thing.
    private async Task<int> TokensAsync(DateTime now, AgentAlertOptions limits, CancellationToken ct)
    {
        var day = now.AddDays(-1);
        var calls = queries.Calls(day.AddDays(-HistoryDays)).Where(call => call.Kind == AgentCallKind.Model);
        var today = await calls.Where(call => call.At >= day).SumAsync(call => (long)call.Tokens, ct);
        var usual = await calls.Where(call => call.At < day).SumAsync(call => (long)call.Tokens, ct) / (double)HistoryDays;

        // Without days to compare with, a first day of work is not strange: only the absolute limit can say so.
        var strange = usual > 0 && today >= limits.TokenMinimum && today > usual * limits.TokenFactor;
        var tooMany = limits.TokensPerDay > 0 && today > limits.TokensPerDay;
        return strange || tooMany ? (int)Math.Clamp(today / 1000, 1, int.MaxValue) : 0;
    }

    private async Task SetAsync(AgentAlertKind kind, int count, DateTime now, CancellationToken ct)
    {
        var open = await db.AgentAlerts.FirstOrDefaultAsync(alert => alert.Kind == kind && alert.ClosedAt == null, ct);
        if (open is null)
        {
            if (count > 0)
                await OpenAsync(kind, count, now, ct);
            return;
        }

        if (count > 0)
        {
            open.LastAt = now;
            open.Count = count;
        }
        else if (now - open.LastAt >= TimeSpan.FromMinutes(options.Value.Alerts.CloseAfterMinutes))
        {
            // Not at the first good look: a problem that comes and goes would tell the staff again every few minutes.
            open.ClosedAt = now;
            logger.LogInformation("Agent alert {Id} is over: {Kind}", open.Id, kind);
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task OpenAsync(AgentAlertKind kind, int count, DateTime now, CancellationToken ct)
    {
        var alert = new AgentAlert { Kind = kind, OpenedAt = now, LastAt = now, Count = count };
        db.AgentAlerts.Add(alert);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { ConstraintName: AgentAlert.OpenIndexName })
        {
            db.Entry(alert).State = EntityState.Detached;
            return;
        }

        AgentMetrics.AlertOpened(kind);
        logger.LogWarning("Agent alert {Id} opened: {Kind}, {Count}", alert.Id, kind, count);
        try
        {
            notifications.Enqueue(
                $"agents-alert:{alert.Id:N}", PushAudience.PlatformStaff(alert.Id),
                new PushNotificationPayload(string.Empty, string.Empty, AgentNotificationTypes.StaffAlert, BookingId: null, Route: string.Empty));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The staff could not be told about agent alert {Id}", alert.Id);
        }
    }
}
