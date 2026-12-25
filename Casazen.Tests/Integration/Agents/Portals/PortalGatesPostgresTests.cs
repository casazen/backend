using System.Net;
using System.Net.Http.Json;
using Casazen.Tests.Integration.Postgres;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Portals;

/// <summary>With the engine on and the sites off, nothing about the sites answers.</summary>
public class PortalGatesPostgresTests(AgentEngineFactory factory) : AgentEngineTestBase(factory)
{
    [PostgresFact]
    public async Task Sites_WithTheirFlagOff_DoNotExist()
    {
        var workspace = await SeedAsync();
        var client = Factory.CreateAuthenticatedClient(workspace.OwnerId, "PropertyOwner,PropertyManager");

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/agents/portals")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/agents/portals/sites")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/agents/portals", new { portalKey = "portale-prova" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Factory.CreateClient().PostAsJsonAsync("/api/webhooks/agent-codes/email", new { })).StatusCode);
    }

    [PostgresFact]
    public async Task Sites_WithoutSignIn_DoNotAnswer() =>
        Assert.Contains((await Factory.CreateClient().GetAsync("/api/agents/portals")).StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.NotFound });
}
