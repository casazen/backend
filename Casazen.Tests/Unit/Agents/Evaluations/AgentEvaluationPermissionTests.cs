using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Core.Options;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Evaluations;

public class AgentEvaluationPermissionTests
{
    [Theory]
    [InlineData("Staging", "test", true, null)]
    [InlineData("Development", null, true, null)]
    [InlineData("Staging", "test", false, AgentEvaluationReasons.NotEnabled)]
    [InlineData("Production", "production", true, AgentEvaluationReasons.Production)]
    [InlineData("Production", null, true, AgentEvaluationReasons.Production)]
    [InlineData("Production", "test", true, AgentEvaluationReasons.Production)]
    [InlineData("Staging", "production", true, AgentEvaluationReasons.Production)]
    [InlineData("Staging", "Production", true, AgentEvaluationReasons.Production)]
    [InlineData("Staging", "un altro nome", true, AgentEvaluationReasons.Production)]
    [InlineData("Production", "production", false, AgentEvaluationReasons.Production)]
    public async Task DeniedAsync_NeedsAnEnvironmentThatIsNotProduction_AndTheConfiguration(string environment, string? hosting, bool enabled, string? reason) =>
        Assert.Equal(reason, await Permission(environment, hosting, enabled).DeniedAsync(CancellationToken.None));

    [Fact]
    public async Task DeniedAsync_EngineOff_SaysSo() =>
        Assert.Equal(AgentEvaluationReasons.EngineOff, await Permission("Staging", "test", true, engine: false).DeniedAsync(CancellationToken.None));

    [Theory]
    [InlineData("giro-1:small", "giro-1", AgentEvaluationSet.Small)]
    [InlineData(" giro-1 : FULL ", "giro-1", AgentEvaluationSet.Full)]
    [InlineData("giro-1:train@2/4,family=pulizie.ritardo,times=3", "giro-1", AgentEvaluationSet.Train)]
    public void ReadStart_CodeAndSelection_AreUnderstood(string wanted, string code, AgentEvaluationSet set)
    {
        var start = AgentEvaluationOptions.ReadStart(wanted);

        Assert.Equal((code, set), (start?.Code, start?.Selection.Set));
    }

    [Theory]
    [InlineData("giro-1")]
    [InlineData(":small")]
    [InlineData("giro-1:enormous")]
    [InlineData("giro-1:7")]
    [InlineData("giro:1:small")]
    public void ReadStart_AnythingElse_StartsNothing(string wanted) => Assert.Null(AgentEvaluationOptions.ReadStart(wanted));

    private static AgentEvaluationPermission Permission(string environment, string? hosting, bool enabled, bool engine = true)
    {
        var options = Mock.Of<IOptionsMonitor<AgentEvaluationOptions>>(monitor => monitor.CurrentValue == new AgentEvaluationOptions { Enabled = enabled });
        var ai = new Mock<IAiRuntimeSettings>();
        ai.Setup(settings => settings.GetEffectiveAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiOptions { Provider = AiOptions.CompatibleProvider, ApiKey = "sk-test", OpenAiBaseUrl = "https://ai.example/v1", Model = "simulated" });
        return new AgentEvaluationPermission(
            Mock.Of<IHostEnvironment>(host => host.EnvironmentName == environment),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["RAILWAY_ENVIRONMENT_NAME"] = hosting }).Build(),
            options,
            Mock.Of<IFeatureFlags>(flags => flags.IsEnabled(FeatureFlags.AgentEngine) == engine),
            ai.Object);
    }
}
