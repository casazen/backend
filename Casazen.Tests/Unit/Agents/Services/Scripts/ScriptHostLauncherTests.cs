using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Services.Scripts;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Services.Scripts;

public class ScriptHostLauncherTests
{
    [Fact]
    public void CreateStartInfo_InheritsNothingFromTheEnvironmentOfTheApplication()
    {
        Assert.NotEmpty(Environment.GetEnvironmentVariables());

        var start = ScriptHostLauncher.CreateStartInfo("/", 32);

        Assert.Equal(["DOTNET_EnableDiagnostics", "DOTNET_EnableWriteXorExecute", "DOTNET_GCHeapHardLimit"], start.Environment.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("8000000", start.Environment["DOTNET_GCHeapHardLimit"]);
        Assert.False(start.UseShellExecute);
        Assert.Equal("dotnet", Path.GetFileName(start.FileName));
        Assert.True(Path.IsPathFullyQualified(start.FileName) && File.Exists(start.FileName), start.FileName);
        Assert.Equal("Casazen.ScriptHost.dll", Path.GetFileName(Assert.Single(start.ArgumentList)));
    }

    [Fact]
    public void Options_InitialValues_AreTheOnesOfTheContract() => Assert.Equal(new AgentScriptLimits(), new AgentScriptOptions().ToLimits());

    [Fact]
    public void Restrict_RequestOverTheCeiling_NeverRaisesALimit()
    {
        var options = new AgentScriptOptions();

        Assert.Equal(options.ToLimits(), options.Restrict(new AgentScriptLimits(int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue)));
        Assert.Equal(new AgentScriptLimits(1, 1, 1, 0, 1), options.Restrict(new AgentScriptLimits(0, -1, 0, -5, int.MinValue)));
        Assert.Equal(new AgentScriptLimits(1_000, 16, 10, 2, 500), options.Restrict(new AgentScriptLimits(1_000, 16, 10, 2, 500)));
    }
}
