using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Web.BackgroundJobs;
using Hangfire;
using Hangfire.Common;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentSweepRegistrationTests
{
    private static IFeatureFlags Flags(bool on)
    {
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.AgentEngine)).Returns(on);
        return flags.Object;
    }

    [Fact]
    public void Configure_EngineOn_LooksEveryMinute()
    {
        var manager = new Mock<IRecurringJobManager>();

        RecurringJobsRegistration.Configure(manager.Object, Flags(on: true));

        manager.Verify(m => m.AddOrUpdate(AgentSweepJob.RecurringJobId, It.Is<Job>(job => job.Type == typeof(AgentSweepJob)), "* * * * *", It.IsAny<RecurringJobOptions>()), Times.Once);
        manager.Verify(m => m.RemoveIfExists(AgentSweepJob.RecurringJobId), Times.Never);
    }

    [Fact]
    public void Configure_EngineOff_TakesTheJobAway()
    {
        var manager = new Mock<IRecurringJobManager>();

        RecurringJobsRegistration.Configure(manager.Object, Flags(on: false));

        manager.Verify(m => m.AddOrUpdate(AgentSweepJob.RecurringJobId, It.IsAny<Job>(), It.IsAny<string>(), It.IsAny<RecurringJobOptions>()), Times.Never);
        manager.Verify(m => m.RemoveIfExists(AgentSweepJob.RecurringJobId), Times.Once);
    }
}
