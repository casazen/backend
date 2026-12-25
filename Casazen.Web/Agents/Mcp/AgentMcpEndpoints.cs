using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Agents.Mcp;

public static class AgentMcpEndpoints
{
    private const int MaxRequestBytes = 256 * 1024;

    public static IApplicationBuilder UseAgentMcpGuard(this IApplicationBuilder app) => app.UseMiddleware<AgentMcpGuard>();

    public static IApplicationBuilder UseAgentMcpOrganizationGate(this IApplicationBuilder app) =>
        app.UseWhen(context => context.Request.Path.StartsWithSegments(AgentMcpResource.Path), branch => branch.UseMiddleware<AgentMcpOrganizationGate>());

    public static void MapAgentMcp(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapMcp(AgentMcpResource.Path)
            .RequireAuthorization(CasazenPolicies.AgentsRead)
            .RequireAuthorization(policy => policy
                .AddAuthenticationSchemes(AgentMcpAuthentication.Scheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => AgentMcpScopes.MayRead(context.User)))
            .RequireRateLimiting(RateLimitPolicies.AgentMcp)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes));

        // Some clients look for the document of this server, others for the one of the whole host.
        foreach (var path in new[] { AgentMcpResource.MetadataPath + AgentMcpResource.Path, AgentMcpResource.MetadataPath })
            endpoints.MapGet(path, Describe).AllowAnonymous().ExcludeFromDescription();
    }

    // Public by its nature: it says where to sign in, before anybody has a token.
    private static IResult Describe(AgentMcpSetup setup) => setup.Resource is not { } resource
        ? Results.NotFound()
        : Results.Json(new Dictionary<string, object>
        {
            ["resource"] = resource.Url,
            ["resource_name"] = "CasaZen",
            ["authorization_servers"] = new[] { resource.SignInUrl },
            ["scopes_supported"] = resource.Scopes,
            ["bearer_methods_supported"] = new[] { "header" },
        });
}
