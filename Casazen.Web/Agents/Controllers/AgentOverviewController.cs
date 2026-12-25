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

[ApiController]
[Route("api/agents/overview")]
[FeatureGate(FeatureFlags.AgentEngine)]
[Authorize(Policy = CasazenPolicies.AgentsRead)]
[PrivateAnswer]
public sealed class AgentOverviewController(IAgentRunService runs, AgentDtoMapper mapper, ITenantContext tenant) : AgentControllerBase(tenant)
{
    [HttpGet]
    public async Task<ActionResult<AgentOverviewDto>> Get(CancellationToken ct)
    {
        var overview = await runs.OverviewAsync(OrgId, UserId, ct);
        return Ok(new AgentOverviewDto(
            overview.Questions.Select(mapper.Summary).ToList(),
            new AgentCountsDto(overview.Flows, overview.RunsToday, overview.MemoryToConfirm, overview.Suggestions)));
    }
}
