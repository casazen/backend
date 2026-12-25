using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Steps;

public class CompliancePilotTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(5, true)]
    public async Task TheProblemsOfTheEvening_AreToldInTheWordsOfTheRules(int problems, bool more)
    {
        var desk = StepDesk.Of("receipts-and-submissions", "spiega");
        desk.Before["abbina"] = AgentJson.ToElement(new { problems = Enumerable.Range(1, problems).Select(number => new { text = $"Problema {number}: rifai l’invio." }) });

        var result = await desk.RunAsync();

        var told = result.Output!.Value.GetProperty("summary").GetString()!;
        Assert.Equal(AgentStepProgress.Completed, result.Progress);
        Assert.StartsWith("Problema 1: rifai l’invio.", told, StringComparison.Ordinal);
        Assert.Equal(more, told.Contains(AgentPilotTexts.Get("ComplianceMore", "it"), StringComparison.Ordinal));
        Assert.Empty(desk.Asked);
    }
}
