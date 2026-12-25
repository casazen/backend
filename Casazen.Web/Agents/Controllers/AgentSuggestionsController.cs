using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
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
[Route("api/agents/suggestions")]
[FeatureGate(FeatureFlags.AgentEngine)]
[FeatureGate(FeatureFlags.AutomationSuggestions)]
[Authorize(Policy = CasazenPolicies.AgentsRead)]
[PrivateAnswer]
public sealed class AgentSuggestionsController(
    IAutomationSuggestions suggestions, IAgentRequestService requests, AgentRequestMapper mapper, IFeatureFlags features, ITenantContext tenant) : AgentControllerBase(tenant)
{
    /// <summary>The suggestions of who asks: what a colleague does is never shown.</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<AgentSuggestionDto>>> List(CancellationToken ct) =>
        Ok((await suggestions.ListAsync(OrgId, UserId, ct)).Select(AgentLearningDtoMapper.Suggestion).ToList());

    [HttpPost("{id:guid}/accept")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<ActionResult<AgentRequestStateDto>> Accept(Guid id, CancellationToken ct)
    {
        var request = await suggestions.AcceptAsync(OrgId, UserId, id, ct);

        // Opened here as well: the app shows this answer at once, and with no question in it the person would not know what to do.
        return Ok(mapper.State(features.IsOn(FeatureFlags.AgentBuilder)
            ? await requests.GetAsync(OrgId, UserId, request.Id, ct)
            : new AgentRequestView(request, AgentRequestState.FromStored(request.StateJson))));
    }

    [HttpPost("{id:guid}/snooze")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<IActionResult> Snooze(Guid id, CancellationToken ct)
    {
        await suggestions.SnoozeAsync(OrgId, UserId, id, ct);
        return NoContent();
    }

    [HttpPost("{id:guid}/dismiss")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(1_024)]
    public async Task<IActionResult> Dismiss(Guid id, [FromBody] DismissAgentSuggestionDto dto, CancellationToken ct)
    {
        await suggestions.DismissAsync(OrgId, UserId, id, dto.Forever, ct);
        return NoContent();
    }
}
