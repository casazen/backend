using Casazen.Infrastructure.Agents.Jobs;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

public static partial class RecurringJobsRegistration
{
    private static void ConfigureAgentImprovement(IRecurringJobManager recurringJobManager, bool enabled)
    {
        if (!enabled)
        {
            recurringJobManager.RemoveIfExists(AgentImprovementJob.RecurringJobId);
            recurringJobManager.RemoveIfExists(AgentImprovementJob.ObservationJobId);
            return;
        }

        var options = new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc };
        recurringJobManager.AddOrUpdate<AgentImprovementJob>(AgentImprovementJob.RecurringJobId, job => job.ExecuteAsync(CancellationToken.None), AgentImprovementJob.Cron, options);
        recurringJobManager.AddOrUpdate<AgentImprovementJob>(AgentImprovementJob.ObservationJobId, job => job.ObserveAsync(CancellationToken.None), AgentImprovementJob.ObservationCron, options);
    }
}
