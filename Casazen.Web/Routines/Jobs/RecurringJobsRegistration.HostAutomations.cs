using Casazen.Web.Routines.Jobs;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

public static partial class RecurringJobsRegistration
{
    private static void ConfigureHostAutomations(IRecurringJobManager recurringJobManager, bool enabled)
    {
        if (!enabled)
        {
            recurringJobManager.RemoveIfExists(HostAutomationJob.RecurringJobId);
            return;
        }

        recurringJobManager.AddOrUpdate<HostAutomationJob>(
            HostAutomationJob.RecurringJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            HostAutomationJob.Cron,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
    }
}
