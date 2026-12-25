using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentFlowUpdateGuardTests
{
    private static readonly Dictionary<string, string> Renamed = new() { ["supplier.request"] = "supplier.ask" };

    private static readonly AgentFlowContent Before = new(
        AgentFlowSamples.Parse(AgentFlowSamples.Cleaning), [new AgentScriptDraft("conti", "return casazen.supplier.request({});", "Chiede.", ["supplier.request"])]);

    private static AgentFlowContent After => new(
        AgentFlowUpdateGuard.Replaced(Before.Definition, Renamed), [new AgentScriptDraft("conti", "return casazen.supplier.ask({});", "Chiede.", ["supplier.ask"])]);

    [Fact]
    public void Differences_OfARename_AreNone()
    {
        Assert.Contains("supplier.ask", After.Definition.Steps[0].Tools);
        Assert.Empty(AgentFlowUpdateGuard.Differences(Before, After, Renamed));
    }

    [Fact]
    public void Differences_OfWhatBelongsToThePerson_AreAlwaysFound()
    {
        var definition = After.Definition;
        AgentFlowDefinition[] changed =
        [
            definition with { Limits = definition.Limits! with { MaxAmount = 61 } },
            definition with { Ask = [] },
            definition with { Goal = definition.Goal! with { Text = "Altro" } },
            definition with { Triggers = [] },
            definition with { Steps = [.. definition.Steps.Skip(1)] },
            definition with { Steps = [definition.Steps[0] with { Tools = [.. definition.Steps[0].Tools, "messages.draft"] }, .. definition.Steps.Skip(1)] },
            definition with { Steps = [.. definition.Steps.Select(step => step with { Message = step.Message is null ? null : "Altro?" })] },
        ];

        Assert.All(changed, next => Assert.Equal(["definition"], AgentFlowUpdateGuard.Differences(Before, After with { Definition = next }, Renamed)));
    }

    [Fact]
    public void Differences_OfTheScripts_TellAFunctionMoreAnotherExplanationAndAStepLess()
    {
        var script = After.Scripts[0];

        Assert.Equal(
            ["scripts.conti.functions"], AgentFlowUpdateGuard.Differences(Before, After with { Scripts = [script with { AllowedFunctions = ["supplier.ask", "messages.draft"] }] }, Renamed));
        Assert.Equal(["scripts.conti.explanation"], AgentFlowUpdateGuard.Differences(Before, After with { Scripts = [script with { Explanation = "Altro." }] }, Renamed));
        Assert.Equal(["scripts"], AgentFlowUpdateGuard.Differences(Before, After with { Scripts = [] }, Renamed));
    }
}
