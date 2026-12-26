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
[Route("api/agents/memory")]
[FeatureGate(FeatureFlags.AgentEngine)]
[FeatureGate(FeatureFlags.AgentMemory)]
[Authorize(Policy = CasazenPolicies.AgentsRead)]
[PrivateAnswer]
public sealed class AgentMemoryController(IAgentMemory memory, IAgentBuilderMemory learned, ITenantContext tenant) : AgentControllerBase(tenant)
{
    private const int MaxSearchLength = 64;

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<AgentMemoryDto>>> List([FromQuery] string? status, [FromQuery] string? scope, [FromQuery] string? q, CancellationToken ct)
    {
        if (!TryRead<AgentMemoryStatus>(status, out var wantedStatus) || !TryRead<AgentMemoryScope>(scope, out var wantedScope) || q?.Length > MaxSearchLength)
            return this.ApiProblem(StatusCodes.Status400BadRequest, "agent_filter_invalid", "AgentFilterInvalid");

        var filter = new AgentMemoryFilter(wantedStatus, wantedScope, q);
        return Ok((await memory.ListAsync(OrgId, UserId, filter, ct)).Concat(await learned.ListAsync(OrgId, UserId, filter, ct)).Select(AgentLearningDtoMapper.Memory).ToList());
    }

    [HttpPost]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(4_096)]
    public async Task<ActionResult<AgentMemoryDto>> Create([FromBody] CreateAgentMemoryDto dto, CancellationToken ct)
    {
        if (!EnumNames.TryParseDefined<AgentMemoryScope>(dto.Scope, out var scope))
            return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, "agent_memory_subject_invalid", "AgentMemorySubjectInvalid");

        var saved = await memory.RememberAsync(OrgId, UserId, new AgentMemoryDraft(scope, dto.SubjectType, dto.SubjectId, dto.Text ?? string.Empty, dto.ExpiresAt), ct);
        return StatusCode(StatusCodes.Status201Created, AgentLearningDtoMapper.Memory(saved));
    }

    [HttpPatch("{id:guid}")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(4_096)]
    public async Task<ActionResult<AgentMemoryDto>> Change(Guid id, [FromBody] ChangeAgentMemoryDto dto, CancellationToken ct) =>
        Ok(AgentLearningDtoMapper.Memory(await memory.ChangeAsync(OrgId, UserId, id, new AgentMemoryChange(dto.Text, dto.ExpiresAt, dto.HasExpiresAt && dto.ExpiresAt is null), ct)));

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        if (!await learned.DeleteAsync(OrgId, UserId, id, ct))
            await memory.DeleteAsync(OrgId, UserId, id, ct);
        return NoContent();
    }

    [HttpPost("{id:guid}/confirm")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<ActionResult<AgentMemoryDto>> Confirm(Guid id, CancellationToken ct) => Ok(AgentLearningDtoMapper.Memory(await memory.ConfirmAsync(OrgId, UserId, id, ct)));

    [HttpPost("{id:guid}/reject")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<IActionResult> Reject(Guid id, CancellationToken ct)
    {
        await memory.RejectAsync(OrgId, UserId, id, ct);
        return NoContent();
    }

    private static bool TryRead<T>(string? text, out T? value)
        where T : struct, Enum
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        if (!EnumNames.TryParseDefined<T>(text, out var known))
            return false;

        value = known;
        return true;
    }
}
