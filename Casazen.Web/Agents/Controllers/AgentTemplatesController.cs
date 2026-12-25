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

/// <summary>The ready flows. Choosing one opens a request of «Affida un lavoro» that already has its draft.</summary>
[ApiController]
[Route("api/agents/templates")]
[FeatureGate(FeatureFlags.AgentEngine)]
[FeatureGate(FeatureFlags.AgentBuilder)]
[Authorize(Policy = CasazenPolicies.AgentsWrite)]
[PrivateAnswer]
public sealed class AgentTemplatesController(IAgentReadyFlows ready, AgentRequestMapper mapper, ITenantContext tenant) : AgentControllerBase(tenant)
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<AgentTemplateDto>>> List(CancellationToken ct) =>
        Ok((await ready.ListAsync(OrgId, UserId, ct))
            .Select(flow => new AgentTemplateDto(flow.Key, flow.Name, flow.Description, [.. flow.Kinds.Select(kind => AgentDtoMapper.NameOf(kind))], flow.UsesAi))
            .ToList());

    [HttpPost("{key}")]
    public async Task<ActionResult<AgentRequestStateDto>> Start(string key, CancellationToken ct) => Ok(mapper.State(await ready.StartAsync(OrgId, UserId, key, ct)));
}
