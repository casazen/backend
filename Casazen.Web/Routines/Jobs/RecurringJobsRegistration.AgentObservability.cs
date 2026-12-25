using Casazen.Infrastructure.Agents.Jobs;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

public static partial class RecurringJobsRegistration
{
    private static void ConfigureAgentObservability(IRecurringJobManager recurringJobManager, bool enabled)
    {
        if (!enabled)
        {
            recurringJobManager.RemoveIfExists(AgentMonitorJob.RecurringJobId);
            return;
        }

        recurringJobManager.AddOrUpdate<AgentMonitorJob>(
            AgentMonitorJob.RecurringJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            AgentMonitorJob.Cron,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
    }
}
