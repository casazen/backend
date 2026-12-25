using System.Text.Json;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

/// <summary>From the request of a supplier the host goes back to the job that opened it.</summary>
public sealed class ServiceRequestAgentRunPostgresTests(CleaningSimulationFactory factory) : IClassFixture<CleaningSimulationFactory>
{
    [PostgresFact]
    public async Task Request_OpenedByAJob_SaysWhichOne()
    {
        var world = new CleaningSimulation(factory, new CleaningScenario("incarico della richiesta", CleaningEnd.Ready), CleaningVariant.OneAgent);
        await world.PlayAsync();
        var (requestId, runId) = await world.InOrgAsync(async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            return (await db.ServiceRequests.Where(row => row.BookingId == world.BookingId).Select(row => row.Id).SingleAsync(), await db.AgentRuns.Where(row => row.BookingId == world.BookingId).Select(row => row.Id).SingleAsync());
        });
        using var host = factory.CreateAuthenticatedClient(world.OwnerId, "PropertyOwner,PropertyManager");

        var opened = await ReadAsync(host, $"/api/service-requests/{requestId}");
        var listed = await ReadAsync(host, $"/api/service-requests?bookingId={world.BookingId}");

        Assert.Equal(runId, opened.GetProperty("agentRunId").GetGuid());
        Assert.Contains($"\"agentRunId\":\"{runId}\"", listed.GetRawText());
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }
}
