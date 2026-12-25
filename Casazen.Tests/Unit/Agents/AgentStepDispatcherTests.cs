using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Agents.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentStepDispatcherTests
{
    private static readonly DateTime Now = new(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly Mock<IBackgroundTenantScope> _tenant = new();

    private static AgentStepContext Context(AgentStepKind kind) => new(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Flusso", new AgentFlowDefinition(), new AgentFlowStep { Key = "passo", Kind = kind },
        new AgentSubject(AgentSubjectTypes.Booking, Guid.NewGuid()), "auth0|test", 1, "run:1", new AgentExecutionLimits(12, 0, null, "EUR", AgentAutonomy.WithinLimits, [], null),
        new Dictionary<string, JsonElement>(), new AgentStepMemory(), null, Now, Now.AddDays(1), 1_000, 4, DryRun: false);

    private Task<AgentStepResult> DispatchAsync(AgentStepContext context, params IAgentStepExecutor[] executors)
    {
        var services = new ServiceCollection().AddSingleton(_tenant.Object);
        foreach (var executor in executors)
            services.AddSingleton(executor);
        return new AgentStepDispatcher(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentStepDispatcher>.Instance)
            .ExecuteAsync(context, CancellationToken.None);
    }

    private static Mock<IAgentStepExecutor> Executor(AgentStepKind kind)
    {
        var executor = new Mock<IAgentStepExecutor>();
        executor.SetupGet(e => e.Kind).Returns(kind);
        return executor;
    }

    [Fact]
    public async Task Step_OfAKindNobodyRuns_GoesToAPersonWithAClearReason()
    {
        var result = await DispatchAsync(Context(AgentStepKind.Webhook), Executor(AgentStepKind.Confirm).Object);

        Assert.Equal((AgentStepProgress.HandOver, AgentReasons.ExecutorMissing), (result.Progress, result.ReasonCode));
    }

    [Fact]
    public async Task Step_ThatRaisesAnError_IsAFailureToTryAgain()
    {
        var broken = Executor(AgentStepKind.Check);
        broken.Setup(e => e.ExecuteAsync(It.IsAny<AgentStepContext>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("Rotto"));

        var result = await DispatchAsync(Context(AgentStepKind.Check), broken.Object);

        Assert.Equal((AgentStepOutcome.Failed, AgentReasons.StepError, true), (result.Outcome, result.ReasonCode, result.Transient));
    }

    [Fact]
    public async Task Step_RunsInItsOrganizationWithTheLastExecutorOfItsKind()
    {
        var context = Context(AgentStepKind.Check);
        var second = Executor(AgentStepKind.Check);
        second.Setup(e => e.ExecuteAsync(context, It.IsAny<CancellationToken>())).ReturnsAsync(AgentStepResult.Done(AgentReasons.Done));

        var result = await DispatchAsync(context, Executor(AgentStepKind.Check).Object, second.Object);

        Assert.Equal(AgentReasons.Done, result.ReasonCode);
        _tenant.Verify(tenant => tenant.EnterOrg(context.OrgId), Times.Once);
    }

    [Fact]
    public async Task Step_WhoseActionAsksTheAi_CostsThatToo()
    {
        var reads = Executor(AgentStepKind.Agent);
        reads.Setup(e => e.ExecuteAsync(It.IsAny<AgentStepContext>(), It.IsAny<CancellationToken>())).Returns(async () =>
        {
            var model = new ScriptedAgentModel().Answers(new { topic = "other" });
            await new UntrustedReader(model, NullLogger<UntrustedReader>.Instance).ReadAsync(
                Guid.NewGuid(), "Buongiorno", """{"type":"object","properties":{"topic":{"enum":["other"]}},"required":["topic"]}""", AgentTokenPurposes.Agents, CancellationToken.None);
            return AgentStepResult.Done(AgentReasons.Done) with { Tokens = 7 };
        });

        var result = await DispatchAsync(Context(AgentStepKind.Agent), reads.Object);

        Assert.True(result.Tokens > 7, $"{result.Tokens} tokens");
        Assert.Null(AgentSpending.Unanswered);
    }
}
