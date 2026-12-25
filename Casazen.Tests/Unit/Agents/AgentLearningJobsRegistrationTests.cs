using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Web.BackgroundJobs;
using Hangfire;
using Hangfire.Common;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentLearningJobsRegistrationTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Configure_WithTheMemoryOrTheSuggestionsOn_LearnsEveryNight(bool memory, bool suggestions)
    {
        var manager = Configure(engine: true, memory, suggestions);

        manager.Verify(m => m.AddOrUpdate(AgentLearningJob.RecurringJobId, It.Is<Job>(job => job.Type == typeof(AgentLearningJob)), AgentLearningJob.Cron, It.IsAny<RecurringJobOptions>()), Times.Once);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public void Configure_WithEverythingOff_StillDeletesTheOldData(bool engine, bool memory, bool suggestions)
    {
        var manager = Configure(engine, memory, suggestions);

        manager.Verify(m => m.AddOrUpdate(AgentLearningJob.RecurringJobId, It.IsAny<Job>(), It.IsAny<string>(), It.IsAny<RecurringJobOptions>()), Times.Never);
        manager.Verify(m => m.RemoveIfExists(AgentLearningJob.RecurringJobId), Times.Once);
        manager.Verify(
            m => m.AddOrUpdate(AgentLearningRetentionJob.RecurringJobId, It.Is<Job>(job => job.Type == typeof(AgentLearningRetentionJob)), AgentLearningRetentionJob.Cron, It.IsAny<RecurringJobOptions>()), Times.Once);
    }

    private static Mock<IRecurringJobManager> Configure(bool engine, bool memory, bool suggestions)
    {
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.AgentEngine)).Returns(engine);
        flags.Setup(f => f.IsEnabled(FeatureFlags.AgentMemory)).Returns(memory);
        flags.Setup(f => f.IsEnabled(FeatureFlags.AutomationSuggestions)).Returns(suggestions);
        var manager = new Mock<IRecurringJobManager>();
        RecurringJobsRegistration.Configure(manager.Object, flags.Object);
        return manager;
    }
}
