using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

/// <summary>
/// The deadlines of the month-end close of the owners in the bell of the administrators of each org (<see cref="OwnerCloseDeadlines"/>), every day at 07:40 Europe/Rome, only while
/// <c>Features:OwnerCloseDeadlineAlerts</c> is on (removed from the schedule otherwise, and the run checks the flag again).
/// </summary>
/// <remarks>
/// Each org in a scope of its own, under its own tenant: an org that fails does not stop the others, and the run fails at the end so that Hangfire runs it again; the delivery keys make
/// the second run write nothing that was already written. Nothing personal in the log: the ids of the orgs, the day and the types.
/// </remarks>
public class OwnerCloseDeadlineAlertsJob(
    IServiceScopeFactory scopeFactory,
    IFeatureFlags featureFlags,
    ILogger<OwnerCloseDeadlineAlertsJob> logger,
    TimeProvider? timeProvider = null)
{
    public const string RecurringJobId = "owner-close-deadline-alerts";

    // Before the working day starts, away from the round hour of the other daily jobs.
    public const string Cron = "40 7 * * *";

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    [AutomaticRetry(Attempts = 3)]
    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.OwnerCloseDeadlineAlerts))
        {
            logger.LogInformation("Owner close deadline alerts: the feature is off, nothing is done");
            return;
        }

        var today = _clock.TodayInRomeAsDateOnly();
        IReadOnlyList<Guid> candidates;
        await using (var listing = scopeFactory.CreateAsyncScope())
            candidates = await listing.ServiceProvider.GetRequiredService<IOwnerCloseDeadlineAlertService>().CandidateOrganizationsAsync(today, cancellationToken);

        var written = 0;
        var failures = new List<Exception>();
        foreach (var orgId in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
                written += await scope.ServiceProvider.GetRequiredService<IOwnerCloseDeadlineAlertService>().AlertAsync(orgId, today, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Owner close deadlines of org {OrgId} could not be told", orgId);
                failures.Add(ex);
            }
        }

        logger.LogInformation(
            "Owner close deadline alerts of {Today}: {Candidates} organizations read, {Written} notifications written, {Failed} failed",
            today,
            candidates.Count,
            written,
            failures.Count);
        if (failures.Count > 0)
            throw new AggregateException($"{failures.Count} organizations could not be told their owner close deadlines", failures);
    }
}
