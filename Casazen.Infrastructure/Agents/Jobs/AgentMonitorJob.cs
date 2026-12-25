using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Infrastructure.Data;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Jobs;

/// <summary>Looks at how the agents are doing on the whole platform: the writes one by one, the alerts, the runs that do not move.</summary>
[DisableConcurrentExecution(timeoutInSeconds: 60)]
public sealed class AgentMonitorJob(
    AppDbContext db, AgentWriteAudit audit, AgentAlerts alerts, AgentEvaluationJanitor janitor, IAgentHealthService health, IFeatureFlags featureFlags, IOptions<AgentObservabilityOptions> options, TimeProvider clock)
{
    public const string RecurringJobId = "agent-monitor";
    public const string Cron = "*/5 * * * *";

    private const int DeletedAtOnce = 5_000;

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.AgentObservability))
            return;

        await audit.RunAsync(ct);
        var stuck = await health.StuckAsync(ct);
        AgentMetrics.Stuck(stuck);
        await alerts.CheckAsync(stuck, ct);
        await janitor.SweepAsync(ct);
        await ForgetAsync(ct);
    }

    private async Task ForgetAsync(CancellationToken ct)
    {
        var before = clock.GetUtcNow().UtcDateTime.AddDays(-Math.Max(options.Value.CallRetentionDays, 1));
        var old = db.AgentCalls.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(call => call.At < before).OrderBy(call => call.At).Select(call => call.Id).Take(DeletedAtOnce);
        await db.AgentCalls.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(call => old.Contains(call.Id)).ExecuteDeleteAsync(ct);
        await db.AgentAlerts.Where(alert => alert.ClosedAt < before).ExecuteDeleteAsync(ct);
    }
}
