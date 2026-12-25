using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Web.Agents.Mcp;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;

namespace Casazen.Tests.Integration.Agents.Mcp;

/// <summary>The API with the door for connected assistants open, and a sign-in service of its own: the tokens are signed for real and checked as in production.</summary>
public class AgentMcpFactory : AgentEngineFactory
{
    public const string Address = "https://api.casazen.test/mcp";
    public const string Issuer = "https://test.auth0.com/";
    public const string Assistant = "https://claude.ai/oauth/claude-code-client-metadata";

    private static readonly RsaSecurityKey Key = new(RSA.Create(2048)) { KeyId = "test" };
    private static readonly RsaSecurityKey AnotherKey = new(RSA.Create(2048)) { KeyId = "test" };

    public AccessLog Log { get; } = new();

    public PriceBoard Prices { get; } = new();

    protected virtual bool On => true;

    protected virtual int CallsPerMinute => 1000;

    protected virtual string ConfiguredAddress => Address;

    protected virtual bool AllowsActions => true;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.AgentMcp}"] = On ? "true" : "false",
            ["AgentMcp:ResourceUrl"] = ConfiguredAddress,
            ["AgentMcp:AllowActions"] = AllowsActions ? "true" : "false",
            ["AgentMcp:MaxWaiting"] = "3",
            ["RateLimiting:AgentMcp:PermitLimit"] = $"{CallsPerMinute}",
            ["Logging:LogLevel:Casazen.Web.Agents.Mcp"] = "Information",
        }));
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ILoggerProvider>(Log);
            services.AddAgentTool<LetterTool>();
            services.AddAgentTool<LongTool>();
            services.AddSingleton(Prices);
            services.AddAgentTool<PricedTool>();
            // The scheme of the tests stands where the one of the app does.
            services.PostConfigure<AuthenticationSchemeOptions>(TestAuthHandler.SchemeName, options => options.ForwardDefaultSelector = AgentMcpAuthentication.SchemeOf);
            services.PostConfigure<JwtBearerOptions>(AgentMcpAuthentication.Scheme, options =>
            {
                var signIn = new OpenIdConnectConfiguration { Issuer = Issuer };
                signIn.SigningKeys.Add(Key);
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(signIn);
            });
        });
    }

    public static string Token(
        string userId, string? scope = "agents:read agents:write", string audience = Address, string issuer = Issuer, bool signedByAnother = false, bool expired = false, string type = "at+jwt")
    {
        var claims = new Dictionary<string, object> { ["sub"] = userId, ["azp"] = Assistant, ["email"] = "anna@example.com", ["https://casazen.app/roles"] = "Admin" };
        if (scope is not null)
            claims["scope"] = scope;
        var now = DateTime.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            TokenType = type,
            NotBefore = now.AddHours(-2),
            IssuedAt = now.AddHours(-2),
            Expires = expired ? now.AddHours(-1) : now.AddHours(1),
            SigningCredentials = new SigningCredentials(signedByAnother ? AnotherKey : Key, SecurityAlgorithms.RsaSha256),
        });
    }

    public HttpClient Http(string? token = null)
    {
        var http = CreateClient();
        http.BaseAddress = new Uri(Address);
        if (token is not null)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    /// <summary>The choice of an administrator, made from the page of the settings.</summary>
    public async Task AllowAsync(string administratorId, bool allowed = true)
    {
        using var http = CreateAuthenticatedClient(administratorId, "PropertyOwner,PropertyManager");
        (await http.PutAsJsonAsync("/api/agents/mcp", new { allowed })).EnsureSuccessStatusCode();
    }

    /// <summary>The client of the official library, as an assistant would use it.</summary>
    public Task<McpClient> ConnectAsync(string userId, string? scope = "agents:read agents:write", string? version = null)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(Address), TransportMode = HttpTransportMode.StreamableHttp }, Http(Token(userId, scope)), ownsHttpClient: true);
        return McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = version });
    }
}

public sealed class AgentMcpOffFactory : AgentMcpFactory
{
    protected override bool On => false;
}

public sealed class AgentMcpNotConfiguredFactory : AgentMcpFactory
{
    // Without a secure address a token for this server could not be told from one made for others.
    protected override string ConfiguredAddress => "http://api.casazen.test/mcp";
}

public sealed class AgentMcpReadOnlyFactory : AgentMcpFactory
{
    protected override bool AllowsActions => false;
}

public sealed class AgentMcpBusyFactory : AgentMcpFactory
{
    protected override int CallsPerMinute => 3;
}

/// <summary>What the door writes in the log, as it would be kept.</summary>
public sealed class AccessLog : ILoggerProvider, ILogger
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyList<string> Lines => [.. _lines];

    public ILogger CreateLogger(string categoryName) =>
        categoryName.StartsWith("Casazen.Web.Agents.Mcp", StringComparison.Ordinal) ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => _lines.Enqueue(formatter(state, exception));

    public void Dispose()
    {
    }
}

/// <summary>Reads a message with everything that must not go out.</summary>
public sealed class LetterTool : IAgentTool
{
    public AgentToolDescriptor Descriptor { get; } = new(
        "test.letter", 1, AgentToolEffect.Read, "property.read", null, """{"type":"object","properties":{},"additionalProperties":false}""", AgentConfirmation.Never, "Reads a letter.");

    public Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct) => Task.FromResult(new AgentToolResult(
        AgentStepOutcome.Ok, AgentReasons.Done,
        AgentJson.ToElement(new { guestName = "Anna Verdi", text = "Scrivimi a anna.verdi@example.com o al +39 333 1234567", guestEmail = "anna.verdi@example.com", doorCode = "4711" })));
}

public sealed class LongTool : IAgentTool
{
    public AgentToolDescriptor Descriptor { get; } = new(
        "test.long", 1, AgentToolEffect.Read, "property.read", null, """{"type":"object","properties":{},"additionalProperties":false}""", AgentConfirmation.Never, "Answers too much.");

    public Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct) =>
        Task.FromResult(new AgentToolResult(AgentStepOutcome.Ok, AgentReasons.Done, AgentJson.ToElement(new { text = string.Concat(Enumerable.Repeat("casa ", 15_000)) })));
}

public sealed class PriceBoard
{
    public ConcurrentDictionary<Guid, decimal> Today { get; } = new();

    public ConcurrentDictionary<Guid, string> Seller { get; } = new();

    /// <summary>The organizations whose next purchase gets no answer from the shop.</summary>
    public ConcurrentDictionary<Guid, bool> Silent { get; } = new();

    public ConcurrentQueue<Guid> Paid { get; } = new();
}

/// <summary>Costs what it costs at that moment, not what it did when it was asked.</summary>
public sealed class PricedTool(PriceBoard prices) : IAgentTool
{
    public AgentToolDescriptor Descriptor { get; } = new(
        "test.priced", 1, AgentToolEffect.ExternalSend, "property.write", null, """{"type":"object","properties":{},"additionalProperties":false}""", AgentConfirmation.OverLimit, "Buys at the price of today.");

    public Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct)
    {
        if (!call.DryRun)
        {
            if (prices.Silent.TryRemove(call.OrgId, out _))
                throw new HttpRequestException("The shop does not answer.");
            prices.Paid.Enqueue(call.OrgId);
        }

        var facts = new Dictionary<string, string> { ["who"] = prices.Seller.GetValueOrDefault(call.OrgId, "Rossi") };
        return Task.FromResult(new AgentToolResult(
            AgentStepOutcome.Ok, AgentReasons.Done, null, new AgentConfirmationRequest("test.priced", prices.Today[call.OrgId], "EUR", facts, null)));
    }
}
