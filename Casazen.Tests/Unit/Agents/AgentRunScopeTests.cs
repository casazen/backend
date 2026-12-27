using Casazen.Core.Agents;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentRunScopeTests
{
    [Fact]
    public void Enter_TheRunWhoseStepIsUnderWay_IsTheCauseAndTheOneActing()
    {
        var run = Guid.NewGuid();

        using (AgentRunScope.Enter(run))
            Assert.Equal<(Guid?, Guid?)>((run, run), (AgentRunScope.Current, AgentRunScope.Acting));

        Assert.Equal<(Guid?, Guid?)>((null, null), (AgentRunScope.Current, AgentRunScope.Acting));
    }

    [Fact]
    public void EnterAsCause_TheRunAnEventComesFrom_IsTheCauseAndNotTheOneActing()
    {
        var run = Guid.NewGuid();

        using (AgentRunScope.EnterAsCause(run))
            Assert.Equal<(Guid?, Guid?)>((run, null), (AgentRunScope.Current, AgentRunScope.Acting));
    }

    [Fact]
    public void EnterAsCause_InsideAStep_GivesTheStepBackWhenItEnds()
    {
        var (step, cause) = (Guid.NewGuid(), Guid.NewGuid());

        using (AgentRunScope.Enter(step))
        {
            using (AgentRunScope.EnterAsCause(cause))
                Assert.Equal<(Guid?, Guid?)>((cause, null), (AgentRunScope.Current, AgentRunScope.Acting));

            Assert.Equal<(Guid?, Guid?)>((step, step), (AgentRunScope.Current, AgentRunScope.Acting));
        }
    }
}
