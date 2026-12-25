using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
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

/// <summary>«Affida un lavoro»: the conversation from the words of a person to what CasaZen does.</summary>
[ApiController]
[Route("api/agents/requests")]
[FeatureGate(FeatureFlags.AgentEngine)]
[FeatureGate(FeatureFlags.AgentBuilder)]
[Authorize(Policy = CasazenPolicies.AgentsWrite)]
[PrivateAnswer]
public sealed class AgentRequestsController(IAgentRequestService requests, AgentRequestMapper mapper, ITenantContext tenant) : AgentControllerBase(tenant)
{
    private const int MaxBodyBytes = 32_768;
    private const int MaxFormBytes = 11 * 1024 * 1024;

    [HttpPost]
    [AiRateLimit]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<AgentRequestStateDto>> Start([FromBody] StartAgentRequestDto dto, CancellationToken ct) =>
        Ok(mapper.State(await requests.StartAsync(OrgId, UserId, new AgentRequestInput(dto.Text ?? string.Empty, PlaceOf(dto)), ct)));

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<AgentRequestStateDto>> Get(Guid id, CancellationToken ct) => Ok(mapper.State(await requests.GetAsync(OrgId, UserId, id, ct)));

    [HttpPost("{id:guid}/answers")]
    [AiRateLimit]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<AgentRequestStateDto>> Answer(Guid id, [FromBody] AnswerAgentRequestDto dto, CancellationToken ct) =>
        Ok(mapper.State(await requests.AnswerAsync(OrgId, UserId, id, dto.Answer ?? string.Empty, dto.QuestionId, ct)));

    [HttpPost("{id:guid}/files")]
    [AiRateLimit]
    [RequestSizeLimit(MaxFormBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxFormBytes)]
    public async Task<ActionResult<AgentRequestStateDto>> Attach(Guid id, IFormFile? file, [FromForm] string? questionId, CancellationToken ct)
    {
        if (file is null)
            return this.ApiProblem(StatusCodes.Status400BadRequest, "agent_request_file_empty", "AgentRequestFileEmpty");

        using var content = new MemoryStream((int)Math.Min(file.Length, MaxFormBytes));
        await file.CopyToAsync(content, ct);
        return Ok(mapper.State(await requests.AttachAsync(OrgId, UserId, id, new AgentRequestUpload(file.FileName, content.ToArray()), questionId, ct)));
    }

    [HttpPost("{id:guid}/confirm")]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<AgentRequestStateDto>> Confirm(Guid id, [FromBody] ConfirmAgentRequestDto dto, CancellationToken ct)
    {
        if (!EnumNames.TryParseDefined<AgentRequestChoice>(dto.Choice, out var choice))
            return this.ApiProblem(StatusCodes.Status400BadRequest, "agent_request_choice_invalid", "AgentRequestChoiceInvalid");

        AgentAutonomy? autonomy = null;
        if (dto.Autonomy is not null)
        {
            if (!EnumNames.TryParseDefined<AgentAutonomy>(dto.Autonomy, out var chosen))
                return this.ApiProblem(StatusCodes.Status400BadRequest, "agent_autonomy_invalid", "AgentAutonomyInvalid");
            autonomy = chosen;
        }

        return Ok(mapper.State(await requests.ConfirmAsync(OrgId, UserId, id, choice, autonomy, ct)));
    }

    private static AgentRequestPlace PlaceOf(StartAgentRequestDto dto)
    {
        string? Read(string key) => dto.Context?.FirstOrDefault(entry => string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
        Guid? ReadId(string key) => Guid.TryParse(Read(key), out var id) && id != Guid.Empty ? id : null;

        return new AgentRequestPlace(AgentRequestIntents.All.FirstOrDefault(intent => intent == Read("intent")), ReadId("propertyId"), ReadId("bookingId"), dto.FlowId ?? ReadId("flowId"));
    }
}
