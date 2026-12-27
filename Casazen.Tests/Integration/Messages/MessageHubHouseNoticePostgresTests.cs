using System.Text.Json;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Agents;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Messages;

/// <summary>The notice an agent sends to who arrives answers nobody, and «Messaggi» still says which agent sent it: the one at work at that moment.</summary>
public sealed class MessageHubHouseNoticePostgresTests(CleaningSimulationFactory factory) : IClassFixture<CleaningSimulationFactory>
{
    [PostgresTheory]
    [InlineData(false, "Pulizie e fornitori")]
    [InlineData(true, "Ospiti")]
    public async Task Thread_HouseNoticeOfAFlow_SaysWhichAgentSentIt(bool manyAgents, string agentName)
    {
        var variant = manyAgents ? CleaningVariant.ManyAgents : CleaningVariant.OneAgent;
        var world = new CleaningSimulation(factory, new CleaningScenario($"avviso di un agente {variant}", CleaningEnd.Ready), variant);
        var played = await world.PlayAsync();
        Assert.True(played is { End: CleaningEnd.Ready, GuestMessages: 1 }, played.Story);
        var runId = await world.InOrgAsync(services => services.GetRequiredService<AppDbContext>().AgentRuns.Where(run => run.BookingId == world.BookingId).Select(run => run.Id).SingleAsync());
        using var host = factory.CreateAuthenticatedClient(world.OwnerId, "PropertyOwner,PropertyManager");

        var response = await host.GetAsync($"/api/messages/threads/direct:{world.NextBookingId}");

        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text}");
        using var thread = JsonDocument.Parse(text);
        var notice = Assert.Single(thread.RootElement.GetProperty("messages").EnumerateArray());
        var agent = notice.GetProperty("agent");
        Assert.Equal(("Automation", agentName, runId), (notice.GetProperty("origin").GetString(), agent.GetProperty("name").GetString(), agent.GetProperty("runId").GetGuid()));
    }
}
