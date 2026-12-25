using Casazen.Core.Agents.Contracts;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Web.Agents.DTOs;
using Casazen.Web.Agents.Mapping;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Casazen.Web.Agents.Controllers;

[ApiController]
[Route("api/agents/webhook-targets")]
[FeatureGate(FeatureFlags.AgentEngine)]
[FeatureGate(FeatureFlags.AgentWebhooks)]
[Authorize(Policy = CasazenPolicies.AgentsRead)]
[PrivateAnswer]
public sealed class AgentWebhookTargetsController(IAgentWebhookTargets targets, ITenantContext tenant) : AgentControllerBase(tenant)
{
    private const int MaxBodyBytes = 8_192;

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<AgentWebhookTargetDto>>> List(CancellationToken ct) =>
        Ok((await targets.ListAsync(OrgId, ct)).Select(AgentDtoMapper.WebhookTarget).ToList());

    [HttpPost]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<AgentWebhookTargetDto>> Add([FromBody] AddAgentWebhookTargetDto dto, CancellationToken ct) =>
        Ok(AgentDtoMapper.WebhookTarget(await targets.AddAsync(OrgId, UserId, dto.Host, dto.IncludesGuests ?? false, ct)));

    /// <summary>Confirms the address. The data of the guests need <c>includesGuests: true</c> in the body: an empty confirmation never lets them out.</summary>
    [HttpPost("{id:guid}/confirm")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<AgentWebhookTargetDto>> Confirm(Guid id, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ConfirmAgentWebhookTargetDto? dto, CancellationToken ct) =>
        Ok(AgentDtoMapper.WebhookTarget(await targets.ConfirmAsync(OrgId, UserId, id, dto?.IncludesGuests ?? false, ct)));

    /// <summary>The secret the service checks our signature with. It is in this answer only, and the one before stops.</summary>
    [HttpPost("{id:guid}/secret")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<AgentWebhookSecretDto>> NewSecret(Guid id, CancellationToken ct) => Ok(new AgentWebhookSecretDto(await targets.NewSecretAsync(OrgId, UserId, id, ct)));

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<IActionResult> Remove(Guid id, CancellationToken ct)
    {
        await targets.RemoveAsync(OrgId, UserId, id, ct);
        return NoContent();
    }
}
