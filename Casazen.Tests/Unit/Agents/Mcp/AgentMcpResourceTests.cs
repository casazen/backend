using System.Security.Claims;
using Casazen.Core.Agents.Options;
using Casazen.Web.Agents.Mcp;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Mcp;

public class AgentMcpResourceTests
{
    [Theory]
    [InlineData("https://api.example.com/mcp", null, "https://api.example.com/mcp")]
    [InlineData(null, "https://api.example.com/", "https://api.example.com/mcp")]
    [InlineData(null, "http://localhost:5000", "http://localhost:5000/mcp")]
    public void Address_IsTheConfiguredOneOrTheOneOfTheApi(string? address, string? api, string expected) => Assert.Equal(expected, From(address, api)?.Url);

    [Theory]
    [InlineData("http://api.example.com/mcp")]
    [InlineData("https://api.example.com/")]
    [InlineData("https://api.example.com/mcp/")]
    [InlineData("https://api.example.com/other/mcp")]
    [InlineData("https://api.example.com/mcp?org=1")]
    [InlineData("https://someone@api.example.com/mcp")]
    [InlineData("api.example.com/mcp")]
    public void Address_ThatCannotBeAnAudience_KeepsTheDoorClosed(string address) => Assert.Null(From(address));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("YOUR_AUTH0_DOMAIN")]
    public void SignIn_NotConfigured_KeepsTheDoorClosed(string? domain) =>
        Assert.Null(AgentMcpResource.From(new AgentMcpOptions { ResourceUrl = "https://api.example.com/mcp" }, null, domain));

    [Theory]
    [InlineData("api.example.com", true)]
    [InlineData("API.example.com:443", true)]
    [InlineData("api.example.com:8080", false)]
    [InlineData("api.example.com.evil.example", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("", false)]
    public void Host_IsOnlyTheOneOfTheAddress(string host, bool known) => Assert.Equal(known, From("https://api.example.com/mcp")!.IsHost(new HostString(host)));

    [Fact]
    public void Origins_AreTheKnownAssistants_UnlessOthersAreChosen()
    {
        var known = From("https://api.example.com/mcp")!;
        var chosen = AgentMcpResource.From(new AgentMcpOptions { ResourceUrl = "https://api.example.com/mcp", AllowedOrigins = ["https://tools.example.com/"] }, null, "example.eu.auth0.com")!;

        Assert.True(known.IsAllowedOrigin("https://claude.ai") && known.IsAllowedOrigin("https://chatgpt.com"));
        Assert.False(known.IsAllowedOrigin("https://tools.example.com"));
        Assert.True(chosen.IsAllowedOrigin("https://tools.example.com"));
        Assert.False(chosen.IsAllowedOrigin("https://claude.ai"));
    }

    [Fact]
    public void Scopes_WithActionsOff_AreOnlyTheOneToRead()
    {
        var resource = AgentMcpResource.From(new AgentMcpOptions { ResourceUrl = "https://api.example.com/mcp", AllowActions = false }, null, "example.eu.auth0.com")!;

        Assert.Equal([AgentMcpScopes.Read], resource.Scopes);
        Assert.Equal("Bearer resource_metadata=\"https://api.example.com/.well-known/oauth-protected-resource/mcp\", scope=\"agents:read\"", resource.Challenge());
    }

    [Theory]
    [InlineData("agents:read", true, false)]
    [InlineData("openid agents:write", true, true)]
    [InlineData("agents:readonly", false, false)]
    [InlineData("", false, false)]
    public void Scope_IsReadWordByWord(string scope, bool mayRead, bool mayWrite)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(AgentMcpScopes.ClaimType, scope)], "test"));

        Assert.Equal((mayRead, mayWrite), (AgentMcpScopes.MayRead(user), AgentMcpScopes.MayWrite(user)));
    }

    private static AgentMcpResource? From(string? address, string? api = null) => AgentMcpResource.From(new AgentMcpOptions { ResourceUrl = address }, api, "example.eu.auth0.com");
}
