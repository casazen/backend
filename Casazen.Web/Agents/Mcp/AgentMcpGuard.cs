using Casazen.Core.Agents;
using Casazen.Core.Features;

namespace Casazen.Web.Agents.Mcp;

/// <summary>
/// Stands before the sign-in: with the function off, or not configured, the address does not exist. A page open in a browser could reach the server under a name it controls
/// (DNS rebinding) or from an origin nobody chose: the host and the origin have to be the known ones.
/// </summary>
public sealed class AgentMcpGuard(RequestDelegate next, IFeatureFlags featureFlags, AgentMcpSetup setup, ILogger<AgentMcpGuard> logger)
{
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var request = context.Request;
        var isServer = request.Path.StartsWithSegments(AgentMcpResource.Path);
        if (!isServer && !request.Path.StartsWithSegments(AgentMcpResource.MetadataPath))
            return next(context);

        if (!featureFlags.IsOn(FeatureFlags.AgentMcp) || setup.Resource is not { } resource)
            return EndAsync(context, StatusCodes.Status404NotFound);
        if (resource.IsHost(request.Host) && (!isServer || request.Headers.Origin.Count == 0 || resource.IsAllowedOrigin(request.Headers.Origin.ToString())))
            return next(context);

        logger.LogWarning("A call to the door for connected assistants was refused: unknown host or origin");
        return EndAsync(context, StatusCodes.Status403Forbidden);
    }

    private static Task EndAsync(HttpContext context, int status)
    {
        context.Response.StatusCode = status;
        return Task.CompletedTask;
    }
}
