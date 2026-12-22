using Casazen.Core.Suppliers;
using Casazen.Web.Configuration;
using Casazen.Web.Controllers;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Net.Http.Headers;

namespace Casazen.Web.Infrastructure;

public interface ICorsOriginSource
{
    ValueTask<bool> IsOriginAllowedAsync(string origin, PathString requestPath, CancellationToken cancellationToken);
}

/// <summary>
/// CORS policy of the web app (FD-17, A3-29 / A9-28): only the configured origins (<see cref="CorsOriginAllowList"/>)
/// plus whatever an <see cref="ICorsOriginSource"/> accepts. No credentials for the API (it authenticates with a Bearer token
/// and uses no cookie); the SignalR hubs under <c>/hubs</c> allow them, as the SignalR client asks.
/// </summary>
public sealed class CasazenCorsPolicyProvider(
    CorsOriginAllowList allowList,
    IEnumerable<ICorsOriginSource> originSources) : ICorsPolicyProvider
{
    public const string PolicyName = "AllowFrontend";

    public async Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName)
    {
        if (policyName is not null && !string.Equals(policyName, PolicyName, StringComparison.Ordinal))
            return null;

        var origin = context.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin) || allowList.IsOriginAllowed(origin))
            return BuildPolicy(allowList.IsOriginAllowed, context.Request.Path);

        foreach (var source in originSources)
        {
            if (await source.IsOriginAllowedAsync(origin, context.Request.Path, context.RequestAborted))
                return BuildPolicy(candidate => string.Equals(candidate, origin, StringComparison.OrdinalIgnoreCase), context.Request.Path);
        }

        return BuildPolicy(allowList.IsOriginAllowed, context.Request.Path);
    }

    private static CorsPolicy BuildPolicy(Func<string, bool> isOriginAllowed, PathString requestPath)
    {
        var builder = new CorsPolicyBuilder()
            .SetIsOriginAllowed(isOriginAllowed)
            .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS")
            // Idempotency-Key: the key of a payment the host records (SR-06b); without it the browser's preflight refuses the call.
            // X-SignalR-User-Agent: sent by the SignalR browser client on its negotiate request (the hubs only use it).
            // X-Casazen-Delegated-Supplier: the agency working in a trusted supplier's portal on its behalf (SupplierDelegation).
            .WithHeaders("Authorization", "X-Demo-Workspace", "Content-Type", "Accept", "X-Requested-With", "Idempotency-Key", "X-SignalR-User-Agent", "X-Storefront-Chat", SupplierDelegation.HeaderName)
            .WithExposedHeaders(CalendarChangesController.TruncatedHeader, HeaderNames.ContentDisposition, SwissComplianceController.RetentionYearsHeader);

        // The SignalR client negotiates with credentials included by default: the hubs answer Access-Control-Allow-Credentials for the
        // allowed origins (echoed one by one, never "*"). The API itself stays without credentials: it uses no cookie.
        if (requestPath.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase))
            builder.AllowCredentials();

        return builder.Build();
    }
}
