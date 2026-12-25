using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Core.Validation;
using Casazen.Web.Agents.DTOs;
using Casazen.Web.Agents.Mapping;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Agents.Controllers;

[ApiController]
[Route("api/agents/runs")]
[FeatureGate(FeatureFlags.AgentEngine)]
[Authorize(Policy = CasazenPolicies.AgentsRead)]
[PrivateAnswer]
public sealed class AgentRunsController(IAgentRunService runs, AgentDtoMapper mapper, ITenantContext tenant) : AgentControllerBase(tenant)
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<AgentRunSummaryDto>>> List([FromQuery] Guid? flowId, [FromQuery] string? status, [FromQuery] Guid? subjectId, CancellationToken ct)
    {
        AgentRunStatus? wanted = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!EnumNames.TryParseDefined<AgentRunStatus>(status, out var known))
                return this.ApiProblem(StatusCodes.Status400BadRequest, "agent_filter_invalid", "AgentFilterInvalid");
            wanted = known;
        }

        return Ok((await runs.ListAsync(OrgId, UserId, new AgentRunFilter(flowId, wanted, subjectId), ct)).Select(mapper.Summary).ToList());
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<AgentRunDetailDto>> Get(Guid id, CancellationToken ct) => Ok(mapper.Detail(await runs.GetAsync(OrgId, UserId, id, ct)));

    [HttpPost("{id:guid}/answer")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(16_384)]
    public async Task<ActionResult<AgentRunDetailDto>> Answer(Guid id, [FromBody] AnswerAgentRunDto dto, CancellationToken ct)
    {
        if (dto.Option == AgentAnswerOptions.Reject && !string.IsNullOrWhiteSpace(dto.Reason) && ApprovalQueueRules.NormalizeRejectionReason(dto.Reason) is null)
            return this.ApiProblem(StatusCodes.Status400BadRequest, "agent_reject_reason_too_long", "AgentRejectReasonTooLong", ApprovalQueueItem.RejectionReasonMaxLength);

        return Ok(mapper.Detail(await runs.AnswerAsync(OrgId, UserId, id, dto.WaitId, dto.Option ?? string.Empty, dto.Value, dto.Reason, ct)));
    }

    [HttpPost("{id:guid}/take-over")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<ActionResult<AgentRunDetailDto>> TakeOver(Guid id, CancellationToken ct) => Ok(mapper.Detail(await runs.TakeOverAsync(OrgId, UserId, id, ct)));

    [HttpPost("{id:guid}/cancel")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<ActionResult<AgentRunDetailDto>> Cancel(Guid id, CancellationToken ct) => Ok(mapper.Detail(await runs.CancelAsync(OrgId, UserId, id, ct)));

    [HttpPost("{id:guid}/resume")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<ActionResult<AgentRunDetailDto>> Resume(Guid id, CancellationToken ct) => Ok(mapper.Detail(await runs.ResumeAsync(OrgId, UserId, id, ct)));
}
