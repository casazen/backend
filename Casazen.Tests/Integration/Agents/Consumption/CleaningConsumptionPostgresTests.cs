using Casazen.Tests.Integration.Postgres;
using Xunit;
using Xunit.Abstractions;

namespace Casazen.Tests.Integration.Agents.Consumption;

/// <summary>What a cleaning between two stays spends at the AI, from the request to the guest who is told that the house is ready.</summary>
public sealed class CleaningConsumptionPostgresTests(CleaningSimulationFactory factory, ITestOutputHelper output) : IClassFixture<CleaningSimulationFactory>
{
    [PostgresTheory]
    [InlineData("risponde subito", 0, 0)]
    [InlineData("rifiuta la prima", 0, 0)]
    [InlineData("accetta a un prezzo suo, entro il limite", 0, 0)]
    [InlineData("rifiutano tutte, decide la persona", 1, 6_900)]
    [InlineData("risponde subito", 3, 11_700, true)]
    [InlineData("rifiuta la prima", 7, 35_600, true)]
    public async Task Cleaning_StaysWithinItsCeiling(string name, int calls, long tokens, bool inOwnWords = false)
    {
        var world = new CleaningSimulation(factory, CleaningScenarios.All.Single(row => row.Name == name), inOwnWords ? CleaningVariant.OneAgentInOwnWords : CleaningVariant.OneAgent);

        await world.PlayAsync();

        factory.Meter.Of($"pulizia{(inOwnWords ? " (testo della persona)" : string.Empty)}: {name}", world.OrgId).StaysWithin(calls, tokens, output);
    }
}
