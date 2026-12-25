using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Data;
using Casazen.Web.Agents.Hubs;
using Casazen.Web.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class SignalRAgentRealtimePublisherTests
{
    private static readonly Guid OrgId = Guid.NewGuid();
    private static readonly Guid House = Guid.NewGuid();

    private readonly Mock<IHubClients> _clients = new();
    private readonly Mock<IClientProxy> _proxy = new();
    private readonly Mock<IAgentAccess> _access = new();
    private readonly Mock<IAgentReachReader> _reaches = new();
    private readonly string _database = $"agent-realtime-{Guid.NewGuid()}";

    private SignalRAgentRealtimePublisher Publisher()
    {
        _clients.Setup(c => c.Group(It.IsAny<string>())).Returns(_proxy.Object);
        var hub = new Mock<IHubContext<NotificationsHub>>();
        hub.Setup(h => h.Clients).Returns(_clients.Object);
        var texts = new Mock<IAgentTextRenderer>();
        texts.Setup(t => t.Question(It.IsAny<AgentQuestion>(), null)).Returns(new AgentQuestionText("Procedo?", null, new Dictionary<string, string>()));
        var services = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseInMemoryDatabase(_database))
            .AddSingleton(Mock.Of<IBackgroundTenantScope>())
            .AddSingleton(_access.Object)
            .AddSingleton(_reaches.Object)
            .AddSingleton(texts.Object)
            .BuildServiceProvider();
        return new SignalRAgentRealtimePublisher(hub.Object, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SignalRAgentRealtimePublisher>.Instance);
    }

    private async Task PersonAsync(string id, AgentReach? reach, bool active = true, Guid? orgId = null, bool reads = true)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_database).Options);
        db.Users.Add(new User { Id = id, Email = $"{Guid.NewGuid():N}@example.com", FirstName = "Prova", LastName = "Prova", OrgId = orgId ?? OrgId, IsActive = active });
        await db.SaveChangesAsync();
        _reaches.Setup(r => r.ReachAsync(OrgId, id, It.IsAny<CancellationToken>())).ReturnsAsync(reach);
        _access.Setup(a => a.CanAsync(OrgId, id, HostPermissions.AgentsRead, It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ReturnsAsync(reads);
    }

    [Fact]
    public async Task RunChanged_ReachesOnlyWhoMayOpenIt()
    {
        var everywhere = new AgentReach(null!, null, true);
        await PersonAsync("auth0|admin", everywhere);
        await PersonAsync("auth0|house", new AgentReach(null!, new HashSet<Guid> { House }, false));
        await PersonAsync("auth0|other-house", new AgentReach(null!, new HashSet<Guid> { Guid.NewGuid() }, false));
        await PersonAsync("auth0|out", null);
        await PersonAsync("auth0|no-agents", everywhere, reads: false);
        await PersonAsync("auth0|inactive", everywhere, active: false);
        await PersonAsync("auth0|elsewhere", everywhere, orgId: Guid.NewGuid());
        var (runId, flowId) = (Guid.NewGuid(), Guid.NewGuid());

        await Publisher().RunChangedAsync(OrgId, runId, flowId, House, AgentRunStatus.WaitingPerson, CancellationToken.None);

        Assert.Equal(
            new[] { NotificationsHub.GroupFor("auth0|admin"), NotificationsHub.GroupFor("auth0|house") }.Order(),
            _clients.Invocations.Select(call => (string)call.Arguments[0]).Order());
        _proxy.Verify(p => p.SendCoreAsync("agentRunChanged", It.Is<object?[]>(args => args.Single()!.Equals(new AgentRunChangedMessage(runId, flowId, "waitingPerson"))), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Question_CarriesItsTitle_AndAHubThatFailsStopsNobody()
    {
        await PersonAsync("auth0|admin", new AgentReach(null!, null, true));
        var question = new AgentQuestion(AgentReasons.ConfirmStep, new Dictionary<string, string>(), []);
        var runId = Guid.NewGuid();
        var publisher = Publisher();

        await publisher.QuestionAsync(OrgId, runId, null, question, CancellationToken.None);
        _proxy.Verify(p => p.SendCoreAsync("agentQuestion", It.Is<object?[]>(args => args.Single()!.Equals(new AgentQuestionMessage(runId, "Procedo?"))), It.IsAny<CancellationToken>()), Times.Once);

        _proxy.Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HubException("down"));
        await publisher.QuestionAsync(OrgId, runId, null, question, CancellationToken.None);
    }
}
