using Casazen.Infrastructure.Agents.Jobs;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

public static partial class RecurringJobsRegistration
{
    private static void ConfigureAgentFlowUpdates(IRecurringJobManager recurringJobManager, bool enabled)
    {
        if (!enabled)
        {
            recurringJobManager.RemoveIfExists(AgentFlowUpdateJob.RecurringJobId);
            return;
        }

        recurringJobManager.AddOrUpdate<AgentFlowUpdateJob>(
            AgentFlowUpdateJob.RecurringJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            AgentFlowUpdateJob.Cron,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

        // The start of the application is when a release may have changed the functions: the flows do not wait for the next hour.
        recurringJobManager.Trigger(AgentFlowUpdateJob.RecurringJobId);
    }
}
