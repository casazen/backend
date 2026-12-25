using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Mcp;

/// <summary>What the page «Collega un assistente» reads and changes.</summary>
public abstract class AgentMcpConnectionTestBase(AgentMcpFactory factory)
{
    protected const string Url = "/api/agents/mcp";
    protected const string Manager = "PropertyOwner,PropertyManager";

    protected AgentMcpFactory World { get; } = factory;

    protected async Task<string> AnswerAsync(string userId)
    {
        using var http = World.CreateAuthenticatedClient(userId, Manager);
        var response = await http.GetAsync(Url);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadAsStringAsync();
    }

    protected async Task<string> AnswerOfAllowedAsync()
    {
        var (ownerId, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(World);
        await World.AllowAsync(ownerId);
        return await AnswerAsync(ownerId);
    }
}

public class AgentMcpConnectionPostgresTests(AgentMcpFactory factory) : AgentMcpConnectionTestBase(factory), IClassFixture<AgentMcpFactory>
{
    private const string SwitchedOff = """{"available":false,"url":null,"canAct":false,"allowed":false,"canManage":true,"reasonCode":"org_off"}""";

    [PostgresFact]
    public async Task Organization_ThatNeverChose_IsSwitchedOff_EvenAfterItSavedTheOtherRules()
    {
        var (ownerId, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(World);
        Assert.Equal(SwitchedOff, await AnswerAsync(ownerId));

        using var http = World.CreateAuthenticatedClient(ownerId, Manager);
        (await http.PutAsJsonAsync("/api/agents/settings", new { defaultMaxAmount = 80 })).EnsureSuccessStatusCode();

        Assert.Equal(SwitchedOff, await AnswerAsync(ownerId));
    }

    [PostgresFact]
    public async Task Address_IsTheOneTheServerDeclares_AndNothingElseIsSaid()
    {
        Assert.Equal($$"""{"available":true,"url":"{{AgentMcpFactory.Address}}","canAct":true,"allowed":true,"canManage":true,"reasonCode":null}""", await AnswerOfAllowedAsync());

        using var http = World.Http();
        var metadata = JsonDocument.Parse(await http.GetStringAsync("/.well-known/oauth-protected-resource/mcp")).RootElement;
        Assert.Equal(AgentMcpFactory.Address, metadata.GetProperty("resource").GetString());
    }

    [PostgresFact]
    public async Task Choice_OfAnAdministrator_IsWrittenInTheActivityLog_OnlyWhenItChanges()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(World);

        foreach (var allowed in new[] { false, true, true, false })
            await World.AllowAsync(ownerId, allowed);

        Assert.Equal(SwitchedOff, await AnswerAsync(ownerId));
        await World.WithDbAsync(async db =>
        {
            var lines = await db.OrgActivityEntries.IgnoreQueryFilters().AsNoTracking()
                .Where(entry => entry.OrgId == orgId && entry.Type == OrgActivityType.OrgSettingsChanged)
                .ToListAsync();
            Assert.All(lines, line => Assert.Equal((ownerId, orgId.ToString()), (line.ActorUserId, line.SubjectId)));
            Assert.Equal(["outsideAssistantsOff", "outsideAssistantsOn"], lines.Select(line => JsonDocument.Parse(line.DetailsJson).RootElement.GetProperty("part").GetString()).Order(StringComparer.Ordinal));
        });
    }

    [PostgresTheory]
    [InlineData(OrgRole.PropertyManager)]
    [InlineData(OrgRole.Accountant)]
    public async Task Choice_OfSomebodyElse_IsRefused(OrgRole role)
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(World);
        var colleague = await OrgTeamHttp.AddMemberAsync(World, orgId, role, ["short-rent"]);
        using var http = World.CreateAuthenticatedClient(colleague, "PropertyManager");

        var response = await http.PutAsJsonAsync(Url, new { allowed = true });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("agent_settings_administrators_only", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(SwitchedOff.Replace("\"canManage\":true", "\"canManage\":false", StringComparison.Ordinal), await AnswerAsync(colleague));
        Assert.Equal(SwitchedOff, await AnswerAsync(ownerId));
    }

    [PostgresFact]
    public async Task Choice_ThatIsNotSaid_IsNotGuessed()
    {
        var (ownerId, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(World);
        using var http = World.CreateAuthenticatedClient(ownerId, Manager);

        Assert.Equal(HttpStatusCode.BadRequest, (await http.PutAsJsonAsync(Url, new { })).StatusCode);
        Assert.Equal(SwitchedOff, await AnswerAsync(ownerId));
    }

    [PostgresFact]
    public async Task Address_WithoutSigningIn_IsNotGiven()
    {
        using var http = World.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(Url)).StatusCode);
    }
}

public class AgentMcpConnectionOffPostgresTests(AgentMcpOffFactory factory) : AgentMcpConnectionTestBase(factory), IClassFixture<AgentMcpOffFactory>
{
    [PostgresFact]
    public async Task Function_SwitchedOff_GivesNoAddress() =>
        Assert.Equal("""{"available":false,"url":null,"canAct":false,"allowed":true,"canManage":true,"reasonCode":"off"}""", await AnswerOfAllowedAsync());
}

public class AgentMcpConnectionNotConfiguredPostgresTests(AgentMcpNotConfiguredFactory factory) : AgentMcpConnectionTestBase(factory), IClassFixture<AgentMcpNotConfiguredFactory>
{
    [PostgresFact]
    public async Task Server_WithoutItsAddress_SaysSo() =>
        Assert.Equal("""{"available":false,"url":null,"canAct":false,"allowed":true,"canManage":true,"reasonCode":"not_configured"}""", await AnswerOfAllowedAsync());
}

public class AgentMcpConnectionReadOnlyPostgresTests(AgentMcpReadOnlyFactory factory) : AgentMcpConnectionTestBase(factory), IClassFixture<AgentMcpReadOnlyFactory>
{
    [PostgresFact]
    public async Task Actions_SwitchedOff_LeaveOnlyTheReading() =>
        Assert.Equal($$"""{"available":true,"url":"{{AgentMcpFactory.Address}}","canAct":false,"allowed":true,"canManage":true,"reasonCode":null}""", await AnswerOfAllowedAsync());
}
