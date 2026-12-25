using Casazen.Core.Agents;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Jobs;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

public static partial class RecurringJobsRegistration
{
    private static void ConfigureAgentLearning(IRecurringJobManager recurringJobManager, IFeatureFlags featureFlags)
    {
        recurringJobManager.AddOrUpdate<AgentLearningRetentionJob>(
            AgentLearningRetentionJob.RecurringJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            AgentLearningRetentionJob.Cron,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });

        if (!featureFlags.IsOn(FeatureFlags.AgentMemory) && !featureFlags.IsOn(FeatureFlags.AutomationSuggestions))
        {
            recurringJobManager.RemoveIfExists(AgentLearningJob.RecurringJobId);
            return;
        }

        recurringJobManager.AddOrUpdate<AgentLearningJob>(
            AgentLearningJob.RecurringJobId,
            job => job.ExecuteAsync(CancellationToken.None),
            AgentLearningJob.Cron,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
    }
}
