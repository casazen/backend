using Casazen.Web.Cleaning.Jobs;
using Casazen.Web.Regulatory.Jobs;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

public static partial class RecurringJobsRegistration
{
    private static void ConfigureHostTaskAutomation(IRecurringJobManager recurringJobManager, bool enabled)
    {
        if (!enabled)
        {
            recurringJobManager.RemoveIfExists(AlloggiatiAccountReceiptsJob.RecurringJobId);
            recurringJobManager.RemoveIfExists(UsualCleaningJob.RecurringJobId);
            return;
        }

        recurringJobManager.AddOrUpdate<AlloggiatiAccountReceiptsJob>(
            AlloggiatiAccountReceiptsJob.RecurringJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            AlloggiatiAccountReceiptsJob.Cron,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        recurringJobManager.AddOrUpdate<UsualCleaningJob>(
            UsualCleaningJob.RecurringJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            UsualCleaningJob.Cron,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
    }
}
