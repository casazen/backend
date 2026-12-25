using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Web.BackgroundJobs;
using Hangfire;
using Hangfire.Common;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentMonitorRegistrationTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public void Configure_LooksEveryFiveMinutes_OnlyWithObservabilityOn(bool engine, bool observability, bool looks)
    {
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.AgentEngine)).Returns(engine);
        flags.Setup(f => f.IsEnabled(FeatureFlags.AgentObservability)).Returns(observability);
        var manager = new Mock<IRecurringJobManager>();

        RecurringJobsRegistration.Configure(manager.Object, flags.Object);

        manager.Verify(
            m => m.AddOrUpdate(AgentMonitorJob.RecurringJobId, It.Is<Job>(job => job.Type == typeof(AgentMonitorJob)), "*/5 * * * *", It.IsAny<RecurringJobOptions>()),
            looks ? Times.Once : Times.Never);
        manager.Verify(m => m.RemoveIfExists(AgentMonitorJob.RecurringJobId), looks ? Times.Never : Times.Once);
    }
}
