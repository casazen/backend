using Casazen.Core.Agents.Contracts;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Web.Agents.DTOs;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Agents.Controllers;

/// <summary>The address and the key of a flow that starts from outside.</summary>
[ApiController]
[Route("api/agents/flows/{flowId:guid}")]
[FeatureGate(FeatureFlags.AgentEngine)]
[FeatureGate(FeatureFlags.AgentWebhooks)]
[Authorize(Policy = CasazenPolicies.AgentsRead)]
[PrivateAnswer]
public sealed class AgentFlowWebhookController(IAgentWebhookKeys keys, ITenantContext tenant) : AgentControllerBase(tenant)
{
    private const int MaxBodyBytes = 1_024;

    [HttpGet("webhook")]
    public async Task<ActionResult<AgentWebhookAddressDto>> Get(Guid flowId, CancellationToken ct)
    {
        var address = await keys.GetAsync(OrgId, UserId, flowId, ct);
        return Ok(new AgentWebhookAddressDto(address.Url, address.HasKey, address.LastArrivalAt));
    }

    /// <summary>A new key. It is in this answer only, and the one before stops at once.</summary>
    [HttpPost("webhook-key")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<AgentWebhookKeyDto>> NewKey(Guid flowId, CancellationToken ct)
    {
        var key = await keys.CreateAsync(OrgId, UserId, flowId, ct);
        return Ok(new AgentWebhookKeyDto(key.Url, key.Key));
    }

    [HttpDelete("webhook-key")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<IActionResult> Revoke(Guid flowId, CancellationToken ct)
    {
        await keys.RevokeAsync(OrgId, UserId, flowId, ct);
        return NoContent();
    }
}
