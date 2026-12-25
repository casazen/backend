using System.Net;
using Casazen.Core.Entities.Enums;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Mcp;

/// <summary>What an assistant reads leaves CasaZen: the organization of each call decides, whatever token arrives.</summary>
public class AgentMcpOrganizationPostgresTests(AgentMcpFactory factory) : AgentMcpTestBase(factory), IClassFixture<AgentMcpFactory>
{
    [PostgresTheory]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""")]
    [InlineData(ListTools)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"test_look","arguments":{}}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"approval_status","arguments":{}}}""")]
    public async Task Organization_ThatNeverChose_RefusesEveryCall(string body)
    {
        var workspace = await SeedAsync();
        using var http = World.Http(AgentMcpFactory.Token(workspace.OwnerId));

        await AssertRefusedAsync(await PostAsync(http, body));

        Assert.DoesNotContain(World.Probe.Looks, call => call.OrgId == workspace.OrgId);
        Assert.DoesNotContain(World.Log.Lines, line => line.Contains(workspace.OwnerId, StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task Access_AlreadyGiven_StopsWithTheVeryNextCall()
    {
        var workspace = await SeedAllowedAsync();
        using var http = World.Http(AgentMcpFactory.Token(workspace.OwnerId));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(http, ListTools)).StatusCode);

        await World.AllowAsync(workspace.OwnerId, allowed: false);
        await AssertRefusedAsync(await PostAsync(http, ListTools));

        await World.AllowAsync(workspace.OwnerId);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(http, ListTools)).StatusCode);
    }

    [PostgresFact]
    public async Task Organization_ThatLetsThemIn_DoesNotOpenAnother()
    {
        var (open, closed) = (await SeedAllowedAsync(), await SeedAsync());
        using var allowed = World.Http(AgentMcpFactory.Token(open.OwnerId));
        using var refused = World.Http(AgentMcpFactory.Token(closed.OwnerId));

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(allowed, ListTools)).StatusCode);
        await AssertRefusedAsync(await PostAsync(refused, ListTools));
    }

    [PostgresFact]
    public async Task Person_WhoWorksForAnotherOrganizationNow_FollowsItsChoice_WithTheSameToken()
    {
        var (open, closed) = (await SeedAllowedAsync(), await SeedAsync());
        var person = await OrgTeamHttp.AddMemberAsync(World, open.OrgId, OrgRole.PropertyManager, ["short-rent"]);
        using var http = World.Http(AgentMcpFactory.Token(person));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(http, ListTools)).StatusCode);

        await World.WithDbAsync(async db =>
        {
            await db.OrgMembers.IgnoreQueryFilters().Where(member => member.UserId == person).ExecuteUpdateAsync(set => set.SetProperty(member => member.OrgId, closed.OrgId));
            await db.Users.IgnoreQueryFilters().Where(user => user.Id == person).ExecuteUpdateAsync(set => set.SetProperty(user => user.OrgId, closed.OrgId));
        });

        await AssertRefusedAsync(await PostAsync(http, ListTools));
    }

    // The refusal of the organization, told apart from the one of a missing permission: it says what to do and does not send the assistant back to the sign-in.
    private static async Task AssertRefusedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(response.Headers.WwwAuthenticate);
        var error = Json(await response.Content.ReadAsStringAsync()).GetProperty("error");
        Assert.Equal(-32600, error.GetProperty("code").GetInt32());
        Assert.Contains("CasaZen", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }
}
