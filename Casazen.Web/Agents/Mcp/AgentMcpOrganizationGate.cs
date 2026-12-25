using Casazen.Core.Agents.Contracts;
using Casazen.Core.Multitenancy;
using Casazen.Web.Agents.Mapping;
using ModelContextProtocol;

namespace Casazen.Web.Agents.Mcp;

/// <summary>
/// Stands after the sign-in and looks at the organization of this very call: while its administrators have not let the assistants in, not even the list of the functions goes out,
/// whatever token arrives.
/// </summary>
public sealed class AgentMcpOrganizationGate(RequestDelegate next, ILogger<AgentMcpOrganizationGate> logger)
{
    public async Task InvokeAsync(HttpContext context, ITenantContext tenant, IAgentOutsideAccess access, AgentTexts texts)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(texts);

        if (tenant.OrgId is not { } org || await access.IsAllowedAsync(org, context.RequestAborted))
        {
            await next(context);
            return;
        }

        logger.LogInformation("A call of a connected assistant was refused: org {OrgId} does not let the assistants in", org);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        // The protocol lets a refused call carry an error without the number of the request.
        await context.Response.WriteAsJsonAsync(
            new { jsonrpc = "2.0", error = new { code = (int)McpErrorCode.InvalidRequest, message = texts.Reason(AgentOutsideCodes.OrgOff, null, null) } }, context.RequestAborted);
    }
}
