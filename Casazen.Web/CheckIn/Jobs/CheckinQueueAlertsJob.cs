using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.CheckIn.Services;
using Casazen.Web.BackgroundJobs;
using Hangfire;

namespace Casazen.Web.CheckIn.Jobs;

public sealed class CheckinQueueAlertsJob(
    CheckinQueueAlerts alerts,
    IServiceScopeFactory scopes,
    IFeatureFlags flags,
    ILogger<CheckinQueueAlertsJob> logger)
{
    public const string RecurringJobId = "checkin-queue-alerts";

    public const string Cron = "*/15 * * * *";

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (!flags.IsEnabled(FeatureFlags.CheckinQueue))
            return;

        Exception? first = null;
        var raised = 0;
        foreach (var (orgId, bookingIds) in await alerts.CandidatesAsync(cancellationToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
                raised += await scope.ServiceProvider.GetRequiredService<CheckinQueueAlerts>().RaiseDueAsync(orgId, bookingIds, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Check-in queue alerts: the bookings of org {OrgId} were not looked at", orgId);
                first ??= ex;
            }
        }

        logger.LogInformation("Check-in queue alerts: {Raised} alerts raised", raised);
        if (first is not null)
            throw new InvalidOperationException("The alerts of the check-in queue failed for at least one org.", first);
    }
}
