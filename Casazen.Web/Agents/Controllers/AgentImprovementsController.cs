using Casazen.Core.Agents.Contracts;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Web.Agents.DTOs;
using Casazen.Web.Agents.Mapping;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Agents.Controllers;

/// <summary>The better versions of the flows, already tried and still to be accepted by a person.</summary>
[ApiController]
[Route("api/agents/improvements")]
[FeatureGate(FeatureFlags.AgentEngine)]
[FeatureGate(FeatureFlags.AgentImprovement)]
[Authorize(Policy = CasazenPolicies.AgentsRead)]
[PrivateAnswer]
public sealed class AgentImprovementsController(IAgentImprovements improvements, AgentImprovementDtoMapper mapper, ITenantContext tenant) : AgentControllerBase(tenant)
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<AgentImprovementDto>>> List(CancellationToken ct) =>
        Ok((await improvements.ListAsync(OrgId, UserId, ct)).Select(mapper.Improvement).ToList());

    [HttpPost("{id:guid}/accept")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<ActionResult<AgentImprovementAcceptedDto>> Accept(Guid id, CancellationToken ct) =>
        Ok(new AgentImprovementAcceptedDto(await improvements.AcceptAsync(OrgId, UserId, id, ct)));

    [HttpPost("{id:guid}/dismiss")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<IActionResult> Dismiss(Guid id, CancellationToken ct)
    {
        await improvements.DismissAsync(OrgId, UserId, id, ct);
        return NoContent();
    }
}
