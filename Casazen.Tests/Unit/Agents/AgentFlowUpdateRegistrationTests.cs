using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Web.Agents.Hubs;
using Casazen.Web.BackgroundJobs;
using Casazen.Web.Hubs;
using Hangfire;
using Hangfire.Common;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentFlowUpdateRegistrationTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void Start_QueuesTheUpdatesOnlyWithBothFlagsOn(bool engine, bool updates, bool expected)
    {
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(known => known.IsEnabled(FeatureFlags.AgentEngine)).Returns(engine);
        flags.Setup(known => known.IsEnabled(FeatureFlags.AgentFlowUpdates)).Returns(updates);
        var manager = new Mock<IRecurringJobManager>();

        RecurringJobsRegistration.Configure(manager.Object, flags.Object);

        var times = expected ? Times.Once() : Times.Never();
        manager.Verify(known => known.AddOrUpdate(AgentFlowUpdateJob.RecurringJobId, It.IsAny<Job>(), AgentFlowUpdateJob.Cron, It.IsAny<RecurringJobOptions>()), times);
        manager.Verify(known => known.Trigger(AgentFlowUpdateJob.RecurringJobId), times);
        manager.Verify(known => known.RemoveIfExists(AgentFlowUpdateJob.RecurringJobId), expected ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task Notice_ReachesOnlyItsOwnerWithOnlyItsId_AndAFailureStaysHere()
    {
        var id = Guid.NewGuid();
        string? group = null;
        var proxy = new Mock<IClientProxy>();
        var clients = new Mock<IHubClients>();
        clients.Setup(known => known.Group(It.IsAny<string>())).Callback<string>(name => group = name).Returns(proxy.Object);
        var hub = new Mock<IHubContext<NotificationsHub>>();
        hub.SetupGet(known => known.Clients).Returns(clients.Object);
        var publisher = new SignalRAgentNoticePublisher(hub.Object, Mock.Of<IServiceScopeFactory>(), NullLogger<SignalRAgentNoticePublisher>.Instance);

        await publisher.PublishAsync("auth0|anna", id, CancellationToken.None);

        Assert.Equal("user:auth0|anna", group);
        proxy.Verify(
            known => known.SendCoreAsync("agentNotice", It.Is<object?[]>(sent => sent.Length == 1 && sent[0]!.Equals(new AgentNoticeMessage(id))), It.IsAny<CancellationToken>()), Times.Once);

        proxy.Setup(known => known.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("socket"));
        await publisher.PublishAsync("auth0|anna", id, CancellationToken.None);
    }
}
