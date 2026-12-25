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

/// <summary>What CasaZen did to the flows of the person: an update after a release, a flow that waits for credit or for a yes, a flow that is now theirs.</summary>
[ApiController]
[Route("api/agents/notices")]
[FeatureGate(FeatureFlags.AgentEngine)]
[Authorize(Policy = CasazenPolicies.AgentsRead)]
[PrivateAnswer]
public sealed class AgentNoticesController(IAgentNotices notices, AgentDtoMapper mapper, ITenantContext tenant) : AgentControllerBase(tenant)
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<AgentNoticeDto>>> List(CancellationToken ct) =>
        Ok((await notices.ListAsync(OrgId, UserId, ct)).Select(view => mapper.Notice(view.Flow, view.Notice, view.People)).ToList());

    /// <summary>Everybody closes their own notices, so reading is enough to do it.</summary>
    [HttpPost("{id:guid}/seen")]
    public async Task<IActionResult> Seen(Guid id, CancellationToken ct)
    {
        await notices.SeeAsync(OrgId, UserId, id, ct);
        return NoContent();
    }
}
