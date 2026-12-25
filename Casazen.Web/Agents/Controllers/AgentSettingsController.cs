using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Validation;
using Casazen.Web.Agents.DTOs;
using Casazen.Web.Agents.Mapping;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Agents.Controllers;

[ApiController]
[Route("api/agents/settings")]
[FeatureGate(FeatureFlags.AgentEngine)]
[Authorize(Policy = CasazenPolicies.AgentsRead)]
[PrivateAnswer]
public sealed class AgentSettingsController(IAgentSettingsService settings, AgentDtoMapper mapper, ITenantContext tenant) : AgentControllerBase(tenant)
{
    [HttpGet]
    public async Task<ActionResult<AgentSettingsDto>> Get(CancellationToken ct) => Ok(mapper.Settings(await settings.ViewAsync(OrgId, ct)));

    /// <summary>A rule that is not in the body stays as it is.</summary>
    [HttpPut]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(4_096)]
    public async Task<ActionResult<AgentSettingsDto>> Save([FromBody] SaveAgentSettingsDto dto, CancellationToken ct)
    {
        var current = await settings.GetAsync(OrgId, ct);
        var autonomy = current.DefaultAutonomy;
        if (dto.DefaultAutonomy is not null && !EnumNames.TryParseDefined(dto.DefaultAutonomy, out autonomy))
            return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, "agent_autonomy_invalid", "AgentAutonomyInvalid");

        var saved = await settings.SaveAsync(
            OrgId,
            UserId,
            new AgentSettingsChange(
                autonomy,
                dto.DefaultMaxAmount ?? current.DefaultMaxAmount,
                dto.MemoryEnabled ?? current.MemoryEnabled,
                dto.ImprovementsEnabled ?? current.ImprovementsEnabled,
                dto.SuggestionsEnabled ?? current.SuggestionsEnabled),
            ct);
        return Ok(mapper.Settings(saved));
    }
}
