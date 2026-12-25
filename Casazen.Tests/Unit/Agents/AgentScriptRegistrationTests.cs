using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Services.Scripts;
using Casazen.Web.Agents.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentScriptRegistrationTests
{
    [Fact]
    public void AddAgentScripts_ConfiguredLimits_ReachTheServices()
    {
        using var provider = CreateProvider(("AgentScripts:MaxCalls", "7"));

        Assert.IsType<IsolatedScriptRunner>(provider.GetRequiredService<IAgentScriptRunner>());
        Assert.Same(provider.GetRequiredService<IAgentScriptRunner>(), provider.GetRequiredService<IAgentScriptRunner>());
        Assert.IsType<AgentScriptAnalyzer>(provider.GetRequiredService<IAgentScriptAnalyzer>());
        Assert.IsType<AgentScriptService>(provider.GetRequiredService<IAgentScriptService>());
        Assert.Equal(new AgentScriptLimits(MaxCalls: 7), provider.GetRequiredService<IOptions<AgentScriptOptions>>().Value.ToLimits());
    }

    [Theory]
    [InlineData("AgentScripts:MemoryMb", "4096")]
    [InlineData("AgentScripts:MaxConcurrentProcesses", "0")]
    [InlineData("AgentScripts:TimeZone", "Roma")]
    public void AddAgentScripts_ValueThatWouldWeakenTheLimits_IsRefused(string name, string value)
    {
        using var provider = CreateProvider((name, value));

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<AgentScriptOptions>>().Value);
    }

    private static ServiceProvider CreateProvider((string Name, string Value) setting) => new ServiceCollection()
        .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([new(setting.Name, setting.Value)]).Build())
        .AddLogging()
        .AddAgentScripts()
        .BuildServiceProvider();
}
