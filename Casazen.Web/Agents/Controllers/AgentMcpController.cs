using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Web.Agents.DTOs;
using Casazen.Web.Agents.Mcp;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Casazen.Web.Agents.Controllers;

/// <summary>The address a person gives to their own assistant, once an administrator let the assistants in. The sign-in happens in the browser, from the assistant.</summary>
[ApiController]
[Route("api/agents/mcp")]
[FeatureGate(FeatureFlags.AgentEngine)]
[Authorize(Policy = CasazenPolicies.AgentsRead)]
[PrivateAnswer]
public sealed class AgentMcpController(
    AgentMcpSetup setup, IOptions<AgentMcpOptions> options, IFeatureFlags featureFlags, IAgentOutsideAccess outside, IAgentAccess access, ITenantContext tenant) : AgentControllerBase(tenant)
{
    private const string Off = "off";
    private const string NotConfigured = "not_configured";
    private const string OrganizationOff = "org_off";

    [HttpGet]
    public async Task<ActionResult<AgentMcpConnectionDto>> Get(CancellationToken ct) => Ok(await ConnectionAsync(await outside.GetAsync(OrgId, UserId, ct), ct));

    /// <summary>Only an administrator: the choice is about the data of everybody.</summary>
    [HttpPut]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(1_024)]
    public async Task<ActionResult<AgentMcpConnectionDto>> Save([FromBody] SaveAgentMcpConnectionDto dto, CancellationToken ct) =>
        Ok(await ConnectionAsync(await outside.SaveAsync(OrgId, UserId, dto.Allowed!.Value, ct), ct));

    private async Task<AgentMcpConnectionDto> ConnectionAsync(AgentOutsideChoice choice, CancellationToken ct)
    {
        var reason = !featureFlags.IsOn(FeatureFlags.AgentMcp) ? Off : setup.Resource is null ? NotConfigured : !choice.Allowed ? OrganizationOff : null;
        var available = reason is null;
        var canAct = available && options.Value.AllowActions && await access.CanAsync(OrgId, UserId, HostPermissions.AgentsWrite, null, ct);
        return new AgentMcpConnectionDto(available, available ? setup.Resource!.Url : null, canAct, choice.Allowed, choice.CanManage, reason);
    }
}
