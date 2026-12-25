using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Tests.Integration.Agents.Compliance;
using Casazen.Tests.Integration.Postgres;
using Xunit;
using Xunit.Abstractions;

namespace Casazen.Tests.Integration.Agents.Consumption;

/// <summary>What the evening of the receipts spends at the AI: nothing, because the rules explain what is missing too, unless a person changed the task.</summary>
[Collection(ComplianceCollection.Name)]
public sealed class EveningReceiptsConsumptionPostgresTests(ComplianceWorld world, ITestOutputHelper output) : ComplianceTestBase(world)
{
    [PostgresTheory]
    [InlineData(false, false, 0, 0)]
    [InlineData(true, false, 0, 0)]
    [InlineData(true, true, 1, 2_550)]
    public async Task Evening_StaysWithinItsCeiling(bool somethingIsMissing, bool inOwnWords, int calls, long tokens)
    {
        var host = await HostAsync();
        var house = await HouseAsync(host);
        await StayAsync(house, 2, 2, Sent.ByHand);
        Receipt(house, 2, somethingIsMissing ? 3 : 2);
        if (somethingIsMissing)
            World.Model.WillFinish(host.OrgId, summary: "Una ricevuta ha una schedina in più. Guarda sul portale Alloggiati e poi conferma.");

        var run = await RunAsync(host, await StartAsync(host, ReceiptsAndSubmissions.Key, inOwnWords));

        Assert.Equal(somethingIsMissing ? AgentRunStatus.WaitingPerson : AgentRunStatus.Done, run.Status);
        World.Meter.Of($"sera {(somethingIsMissing ? "con un problema" : "senza problemi")}{(inOwnWords ? " (testo della persona)" : string.Empty)}", host.OrgId).StaysWithin(calls, tokens, output);
    }
}
