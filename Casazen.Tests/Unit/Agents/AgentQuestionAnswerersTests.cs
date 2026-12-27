using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Authorization;
using Casazen.Infrastructure.Agents.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentQuestionAnswerersTests
{
    private const string Person = "auth0|collega";
    private const string Tool = "test.order";
    private const string ToolPermission = "property.write";

    private static readonly Guid Org = Guid.NewGuid();

    [Fact]
    public async Task Answerable_ManyQuestionsOnTwoHouses_ReadsEachPermissionOfAHouseOnce()
    {
        var (lake, sea) = (Guid.NewGuid(), Guid.NewGuid());
        var access = new Mock<IAgentAccess>();
        access.Setup(a => a.CanAsync(Org, Person, It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string _, string permission, Guid? house, CancellationToken _) => permission == HostPermissions.AgentsWrite || house == lake);
        var asked = Enumerable.Range(0, 30).Select(index => (Wait: new AgentWait { Tool = Tool }, Run: new AgentRun { PropertyId = index % 2 == 0 ? lake : sea })).ToList();

        var answerable = await Questions(access.Object).AnswerableAsync(Org, Person, asked, CancellationToken.None);

        Assert.Equal(asked.Where(row => row.Run.PropertyId == lake).Select(row => row.Wait.Id).Order(), answerable.Order());
        access.Verify(a => a.CanAsync(Org, Person, It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Exactly(4));
    }

    [Fact]
    public async Task Answerable_WithoutThePermissionOfTheFlows_NeverLooksAtTheTool()
    {
        var access = new Mock<IAgentAccess>();
        access.Setup(a => a.CanAsync(Org, Person, ToolPermission, It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var answerable = await Questions(access.Object).AnswerableAsync(Org, Person, [(new AgentWait { Tool = Tool }, new AgentRun())], CancellationToken.None);

        Assert.Empty(answerable);
        access.Verify(a => a.CanAsync(Org, Person, ToolPermission, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Answerable_QuestionOfNoTool_NeedsOnlyThePermissionOfTheFlows()
    {
        var access = new Mock<IAgentAccess>();
        access.Setup(a => a.CanAsync(Org, Person, HostPermissions.AgentsWrite, It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var wait = new AgentWait();

        var answerable = await Questions(access.Object).AnswerableAsync(Org, Person, [(wait, new AgentRun())], CancellationToken.None);

        Assert.Equal([wait.Id], answerable);
    }

    private static AgentQuestions Questions(IAgentAccess access)
    {
        var tool = new Mock<IAgentTool>();
        tool.SetupGet(t => t.Descriptor).Returns(new AgentToolDescriptor(Tool, 1, AgentToolEffect.ExternalSend, ToolPermission, null, "{}", AgentConfirmation.OverLimit, "Orders."));
        var catalog = new Mock<IAgentToolCatalog>();
        catalog.Setup(c => c.Find(Tool, null)).Returns(tool.Object);
        return new AgentQuestions(null!, access, catalog.Object, null!, null!, null!, null!, null!, null!, TimeProvider.System, NullLogger<AgentQuestions>.Instance);
    }
}
