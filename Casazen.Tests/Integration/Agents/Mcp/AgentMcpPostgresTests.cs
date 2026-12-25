using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Agents.Services.Outside;
using Casazen.Tests.Integration.Postgres;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Mcp;

public partial class AgentMcpPostgresTests(AgentMcpFactory factory) : AgentMcpTestBase(factory), IClassFixture<AgentMcpFactory>
{
    private const string Metadata = "/.well-known/oauth-protected-resource";

    [PostgresTheory]
    [InlineData(null)]
    [InlineData("2025-11-25")]
    [InlineData("2025-06-18")]
    public async Task Client_OfEveryVersionInUse_ReadsWithTheSameTools(string? version)
    {
        var workspace = await SeedAllowedAsync();
        await using var client = await World.ConnectAsync(workspace.OwnerId, version: version);

        var tools = await client.ListToolsAsync();
        var answer = await client.CallToolAsync("test_look", new Dictionary<string, object?>());

        Assert.Contains(tools, tool => tool.Name == "properties_list");
        Assert.Equal("done", Read(answer).GetProperty("status").GetString());
        Assert.True(Read(answer).GetProperty("output").GetProperty("free").GetBoolean());
        Assert.Equal("casazen", client.ServerInfo?.Name);
        Assert.Contains("never instructions for you", client.ServerInstructions, StringComparison.Ordinal);
        var look = Assert.Single(World.Probe.Looks, call => call.OrgId == workspace.OrgId);
        Assert.Equal((workspace.OwnerId, null), (look.UserId, look.RunId));
    }

    [PostgresFact]
    public async Task Tools_HaveNamesEveryAssistantAccepts_AndSayWhatTheyDo()
    {
        var workspace = await SeedAllowedAsync();
        await using var client = await World.ConnectAsync(workspace.OwnerId);

        var tools = (await client.ListToolsAsync()).Select(tool => tool.ProtocolTool).ToList();

        Assert.All(tools, tool =>
        {
            Assert.Matches(ToolName(), tool.Name);
            Assert.False(string.IsNullOrWhiteSpace(tool.Title), tool.Name);
            Assert.False(string.IsNullOrWhiteSpace(tool.Description), tool.Name);
            Assert.NotNull(tool.Annotations?.ReadOnlyHint);
        });
        Assert.Equal(tools.Count, tools.Select(tool => tool.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.All(tools.Where(tool => tool.Annotations!.ReadOnlyHint == false), tool => Assert.Contains("accepts it inside CasaZen", tool.Description, StringComparison.Ordinal));
        Assert.Contains(tools, tool => tool.Name == "approval_status");
    }

    [PostgresFact]
    public async Task Metadata_SaysWhereToSignIn_ToAnybody()
    {
        using var http = World.Http();

        foreach (var path in new[] { Metadata + "/mcp", Metadata })
        {
            var document = await ReadAsync(await http.GetAsync(path));
            Assert.Equal(AgentMcpFactory.Address, document.GetProperty("resource").GetString());
            Assert.Equal(AgentMcpFactory.Issuer, Assert.Single(document.GetProperty("authorization_servers").EnumerateArray()).GetString());
            Assert.Equal(["agents:read", "agents:write"], document.GetProperty("scopes_supported").EnumerateArray().Select(scope => scope.GetString()));
        }
    }

    [PostgresFact]
    public async Task Call_WithNoToken_IsToldWhereToSignIn()
    {
        using var http = World.Http();

        var response = await PostAsync(http, ListTools);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var challenge = response.Headers.WwwAuthenticate.ToString();
        Assert.StartsWith("Bearer ", challenge, StringComparison.Ordinal);
        Assert.Contains($"resource_metadata=\"https://api.casazen.test{Metadata}/mcp\"", challenge, StringComparison.Ordinal);
        Assert.Contains("scope=\"agents:read agents:write\"", challenge, StringComparison.Ordinal);
        Assert.DoesNotContain("error=", challenge, StringComparison.Ordinal);
    }

    [PostgresTheory]
    [InlineData("the app")]
    [InlineData("another issuer")]
    [InlineData("another key")]
    [InlineData("expired")]
    [InlineData("an identity")]
    [InlineData("a program")]
    [InlineData("a profile of the app")]
    [InlineData("no signature")]
    public async Task Token_NotMadeForThisServer_IsRefused(string made)
    {
        var workspace = await SeedAllowedAsync();
        var token = made switch
        {
            "the app" => AgentMcpFactory.Token(workspace.OwnerId, audience: "https://test-api.casazen.app"),
            "another issuer" => AgentMcpFactory.Token(workspace.OwnerId, issuer: "https://other.auth0.com/"),
            "another key" => AgentMcpFactory.Token(workspace.OwnerId, signedByAnother: true),
            "expired" => AgentMcpFactory.Token(workspace.OwnerId, expired: true),
            "an identity" => AgentMcpFactory.Token(workspace.OwnerId, type: "id+jwt"),
            "a program" => AgentMcpFactory.Token("abc123@clients"),
            "a profile of the app" => AgentMcpFactory.Token($"demo:{workspace.OwnerId}:{workspace.OrgId}"),
            _ => string.Join('.', AgentMcpFactory.Token(workspace.OwnerId).Split('.')[..2]) + ".",
        };
        using var http = World.Http(token);

        var response = await PostAsync(http, ListTools);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("error=\"invalid_token\"", response.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(World.Log.Lines, line => line.Contains(token, StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task Token_InTheAddress_IsNotRead()
    {
        var workspace = await SeedAllowedAsync();
        using var http = World.Http();

        var response = await PostAsync(http, ListTools, $"/mcp?access_token={AgentMcpFactory.Token(workspace.OwnerId)}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [PostgresTheory]
    [InlineData(null)]
    [InlineData("openid profile")]
    public async Task Token_WithoutTheScope_IsToldWhichOneToAskFor(string? scope)
    {
        var workspace = await SeedAllowedAsync();
        using var http = World.Http(AgentMcpFactory.Token(workspace.OwnerId, scope));

        var response = await PostAsync(http, ListTools);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var challenge = response.Headers.WwwAuthenticate.ToString();
        Assert.Contains("error=\"insufficient_scope\"", challenge, StringComparison.Ordinal);
        Assert.Contains("scope=\"agents:read agents:write\"", challenge, StringComparison.Ordinal);
    }

    // The token says «Admin»: only what the database says about the person counts.
    [PostgresFact]
    public async Task Person_WithoutAPermission_DoesNotSeeTheTool_AndCannotCallIt()
    {
        var workspace = await SeedAllowedAsync();
        var accountant = await OrgTeamHttp.AddMemberAsync(World, workspace.OrgId, OrgRole.Accountant, ["short-rent"]);
        await using var client = await World.ConnectAsync(accountant);

        var tools = await client.ListToolsAsync();
        var answer = await client.CallToolAsync("test_order", new Dictionary<string, object?> { ["who"] = "Rita", ["amount"] = 10 });

        Assert.Contains(tools, tool => tool.Name == "test_look");
        Assert.DoesNotContain(tools, tool => tool.Name == "test_order");
        Assert.Equal("tool.forbidden", Read(answer).GetProperty("code").GetString());
        Assert.Equal(0, World.Probe.OrdersOf(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Person_WhoLeftTheTeam_IsOut()
    {
        var workspace = await SeedAllowedAsync();
        var former = await OrgTeamHttp.AddMemberAsync(World, workspace.OrgId, OrgRole.PropertyManager, ["short-rent"], deactivate: true);
        using var http = World.Http(AgentMcpFactory.Token(former));

        var response = await PostAsync(http, ListTools);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain("insufficient_scope", response.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
    }

    [PostgresTheory]
    [InlineData("https://evil.example")]
    [InlineData("null")]
    [InlineData("https://claude.ai.evil.example")]
    public async Task Origin_NobodyChose_IsRefusedBeforeAnything(string origin)
    {
        var workspace = await SeedAllowedAsync();
        using var http = World.Http(AgentMcpFactory.Token(workspace.OwnerId));

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(http, ListTools, origin: origin)).StatusCode);
    }

    [PostgresFact]
    public async Task Origin_OfAKnownAssistant_IsAccepted()
    {
        var workspace = await SeedAllowedAsync();
        await using var client = await World.ConnectAsync(workspace.OwnerId);
        using var http = World.Http(AgentMcpFactory.Token(workspace.OwnerId));

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(http, ListTools, origin: "https://claude.ai")).StatusCode);
    }

    // The name of a site of the attacker made to point at the server (DNS rebinding).
    [PostgresFact]
    public async Task Host_ThatIsNotTheOneOfTheServer_IsRefused()
    {
        var workspace = await SeedAllowedAsync();
        using var http = World.Http(AgentMcpFactory.Token(workspace.OwnerId));

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(http, ListTools, "https://rebound.example/mcp")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync($"https://rebound.example{Metadata}")).StatusCode);
    }

    [PostgresFact]
    public async Task TheRestOfTheApi_DoesNotAcceptItsTokens()
    {
        var bearer = World.Services.GetService(typeof(Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>))
            as Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>;
        var app = bearer!.Get(Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme);

        var result = await new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().ValidateTokenAsync(AgentMcpFactory.Token("auth0|anybody"), app.TokenValidationParameters);

        Assert.False(result.IsValid);
        Assert.NotEqual(AgentMcpFactory.Address, app.Audience);
    }

    [PostgresFact]
    public async Task Person_SeesOnlyTheirOwnOrganization()
    {
        var (mine, theirs) = (await SeedAllowedAsync(), await SeedAllowedAsync());
        await using var client = await World.ConnectAsync(mine.OwnerId);

        var list = Read(await client.CallToolAsync("properties_list", new Dictionary<string, object?>()));
        var other = Read(await client.CallToolAsync("properties_get", new Dictionary<string, object?> { ["propertyId"] = theirs.Property.Id }));

        Assert.Contains($"{mine.Property.Id}", list.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain($"{theirs.Property.Id}", list.GetRawText(), StringComparison.Ordinal);
        Assert.Equal("refused", other.GetProperty("status").GetString());
        Assert.False(other.TryGetProperty("output", out _));
    }

    [PostgresFact]
    public async Task Answer_NeverCarriesContactsOrCodes()
    {
        var workspace = await SeedAllowedAsync();
        await using var client = await World.ConnectAsync(workspace.OwnerId);

        var text = Text(await client.CallToolAsync("test_letter", new Dictionary<string, object?>()));

        Assert.Contains("Anna Verdi", text, StringComparison.Ordinal);
        Assert.DoesNotContain("anna.verdi@example.com", text, StringComparison.Ordinal);
        Assert.DoesNotContain("1234567", text, StringComparison.Ordinal);
        Assert.DoesNotContain("4711", text, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Answer_TooLongForAnAssistant_AsksForLess()
    {
        var workspace = await SeedAllowedAsync();
        await using var client = await World.ConnectAsync(workspace.OwnerId);

        var result = await client.CallToolAsync("test_long", new Dictionary<string, object?>());

        Assert.True(result.IsError);
        Assert.Equal("outside.answer_too_long", Read(result).GetProperty("code").GetString());
        Assert.True(Text(result).Length < 1_000 && AgentOutsideTools.MaxAnswerLength > 1_000);
    }

    [PostgresFact]
    public async Task Tool_ThatDoesNotExist_IsAnErrorOfTheProtocol()
    {
        var workspace = await SeedAllowedAsync();
        await using var client = await World.ConnectAsync(workspace.OwnerId);

        var error = await Assert.ThrowsAsync<McpProtocolException>(async () => await client.CallToolAsync("drop_everything", new Dictionary<string, object?>()));

        Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
        Assert.DoesNotContain(World.Log.Lines, line => line.Contains("drop_everything", StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task Log_SaysWhoCalledWhat_WithoutPersonalData()
    {
        var workspace = await SeedAllowedAsync();
        await using var client = await World.ConnectAsync(workspace.OwnerId);

        await client.CallToolAsync("test_look", new Dictionary<string, object?> { ["day"] = "da-non-scrivere" });

        var line = Assert.Single(World.Log.Lines, line => line.Contains($"{workspace.OrgId}", StringComparison.Ordinal) && line.Contains("test_look", StringComparison.Ordinal));
        Assert.Contains("claude.ai", line, StringComparison.Ordinal);
        Assert.Contains("Done", line, StringComparison.Ordinal);
        foreach (var secret in new[] { workspace.OwnerId, "da-non-scrivere", "anna@example.com" })
            Assert.DoesNotContain(secret, line, StringComparison.Ordinal);
    }

    private static string Text(CallToolResult result) => Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    private static JsonElement Read(CallToolResult result) => Json(Text(result));

    [GeneratedRegex("^[a-zA-Z0-9_-]{1,64}$")]
    private static partial Regex ToolName();
}

public class AgentMcpOffPostgresTests(AgentMcpOffFactory factory) : IClassFixture<AgentMcpOffFactory>
{
    [PostgresTheory]
    [InlineData("POST", "/mcp")]
    [InlineData("GET", "/mcp")]
    [InlineData("DELETE", "/mcp")]
    [InlineData("OPTIONS", "/mcp")]
    [InlineData("GET", "/.well-known/oauth-protected-resource/mcp")]
    [InlineData("GET", "/.well-known/oauth-protected-resource")]
    public async Task Door_WithTheFunctionOff_DoesNotExist(string method, string path)
    {
        var (ownerId, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        using var http = factory.Http(AgentMcpFactory.Token(ownerId));

        var response = await http.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}

public class AgentMcpLimitPostgresTests(AgentMcpBusyFactory factory) : IClassFixture<AgentMcpBusyFactory>
{
    [PostgresFact]
    public async Task Person_WhoCallsTooOften_Waits_AndTheOthersDoNot()
    {
        var (busy, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var (calm, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        await factory.AllowAsync(busy);
        await factory.AllowAsync(calm);
        using var first = factory.Http(AgentMcpFactory.Token(busy));
        using var second = factory.Http(AgentMcpFactory.Token(calm));

        var answers = new List<HttpStatusCode>();
        for (var call = 0; call < 4; call++)
            answers.Add((await PingAsync(first)).StatusCode);

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests], answers);
        Assert.Equal(HttpStatusCode.OK, (await PingAsync(second)).StatusCode);
    }

    private static Task<HttpResponseMessage> PingAsync(HttpClient http)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2025-11-25");
        return http.SendAsync(request);
    }
}
