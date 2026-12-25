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

namespace Casazen.Tests.Unit.Agents.Services;

public class AgentStepDispatcherTests
{
    [Fact]
    public async Task Execute_AKindNothingHereCanRun_GoesToAPersonWithAClearReason()
    {
        await using var services = new ServiceCollection().AddScoped(_ => Mock.Of<IBackgroundTenantScope>()).BuildServiceProvider();
        var dispatcher = new AgentStepDispatcher(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentStepDispatcher>.Instance);
        var step = new AgentFlowStep { Key = "avviso", Kind = AgentStepKind.Webhook };

        var result = await dispatcher.ExecuteAsync(
            new AgentStepContext(
                Guid.NewGuid(), null, Guid.NewGuid(), Guid.NewGuid(), "Prova", new AgentFlowDefinition { Steps = [step] }, step, new AgentSubject(AgentSubjectTypes.Booking, Guid.NewGuid()),
                "user", 1, "key", new AgentExecutionLimits(12, 1000, null, "EUR", AgentAutonomy.WithinLimits, [], null), new Dictionary<string, JsonElement>(), new AgentStepMemory(), null,
                DateTime.UtcNow, DateTime.UtcNow.AddHours(1), 1000, 1, DryRun: false),
            CancellationToken.None);

        Assert.Equal((AgentStepProgress.HandOver, AgentReasons.ExecutorMissing), (result.Progress, result.ReasonCode));
    }
}
