using Casazen.Infrastructure.Agents.Jobs;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

public static partial class RecurringJobsRegistration
{
    private static void ConfigureAgentEngine(IRecurringJobManager recurringJobManager, bool enabled)
    {
        if (!enabled)
        {
            recurringJobManager.RemoveIfExists(AgentSweepJob.RecurringJobId);
            recurringJobManager.RemoveIfExists(PortalReminderJob.RecurringJobId);
            return;
        }

        recurringJobManager.AddOrUpdate<AgentSweepJob>(
            AgentSweepJob.RecurringJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            AgentSweepJob.Cron,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

        recurringJobManager.AddOrUpdate<PortalReminderJob>(
            PortalReminderJob.RecurringJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            PortalReminderJob.Cron,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
    }
}
