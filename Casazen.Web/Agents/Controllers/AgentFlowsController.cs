using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Validation;
using Casazen.Web.Agents.DTOs;
using Casazen.Web.Agents.Mapping;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Casazen.Web.Agents.Controllers;

[ApiController]
[Route("api/agents/flows")]
[FeatureGate(FeatureFlags.AgentEngine)]
[Authorize(Policy = CasazenPolicies.AgentsRead)]
[PrivateAnswer]
public sealed class AgentFlowsController(
    IAgentFlowService flows, IAgentRunService runs, IAgentTrialService trials, AgentDtoMapper mapper, ITenantContext tenant) : AgentControllerBase(tenant)
{
    private const int MaxDefinitionBytes = 262_144;
    private const int MaxBodyBytes = 16_384;

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<AgentFlowSummaryDto>>> List([FromQuery] string? status, [FromQuery] string? kind, [FromQuery] string? q, CancellationToken ct)
    {
        if (!TryReadFilter<AgentFlowStatus>(status, out var wantedStatus) || !TryReadFilter<AgentStepKind>(kind, out var wantedKind))
            return this.ApiProblem(StatusCodes.Status400BadRequest, "agent_filter_invalid", "AgentFilterInvalid");

        return Ok((await flows.ListAsync(OrgId, UserId, new AgentFlowFilter(wantedStatus, wantedKind, q), ct)).Select(mapper.Summary).ToList());
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<AgentFlowDetailDto>> Get(Guid id, CancellationToken ct) => Ok(mapper.Detail(await flows.GetAsync(OrgId, UserId, id, ct)));

    [HttpPost]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(MaxDefinitionBytes)]
    public async Task<ActionResult<AgentFlowDetailDto>> Create([FromBody] CreateAgentFlowDto dto, CancellationToken ct)
    {
        AgentAutonomy? autonomy = null;
        if (dto.Autonomy is not null)
            autonomy = ReadAutonomy(dto.Autonomy);

        var definition = ReadDefinition(dto.Definition);
        if (!string.IsNullOrWhiteSpace(dto.Goal))
            definition = definition with { Goal = (definition.Goal ?? new AgentFlowGoal()) with { Text = dto.Goal.Trim() } };

        var created = mapper.Detail(await flows.CreateAsync(OrgId, UserId, new AgentFlowDraft(dto.Name ?? string.Empty, definition, autonomy, dto.PropertyIds), ct));
        return CreatedAtAction(nameof(Get), new { id = created.Id }, created);
    }

    [HttpPatch("{id:guid}")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<AgentFlowDetailDto>> Update(Guid id, [FromBody] UpdateAgentFlowDto dto, CancellationToken ct)
    {
        decimal? amount = null;
        if (dto.MaxAmount.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            amount = dto.MaxAmount.ValueKind == JsonValueKind.Number && dto.MaxAmount.TryGetDecimal(out var number)
                ? number
                : throw new DomainRuleException("agent_amount_invalid", "AgentAmountInvalid");
        }

        var change = new AgentFlowChange(
            dto.Name,
            dto.Autonomy is null ? null : ReadAutonomy(dto.Autonomy),
            amount,
            dto.MaxAmount.ValueKind == JsonValueKind.Null,
            dto.PropertyIds.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : ReadIds(dto.PropertyIds),
            dto.PropertyIds.ValueKind == JsonValueKind.Null,
            dto.OwnerId);
        return Ok(mapper.Detail(await flows.UpdateAsync(OrgId, UserId, id, change, ct)));
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await flows.DeleteAsync(OrgId, UserId, id, ct);
        return NoContent();
    }

    [HttpPost("{id:guid}/versions")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(MaxDefinitionBytes)]
    public async Task<ActionResult<AgentFlowDetailDto>> AddVersion(Guid id, [FromBody] CreateAgentFlowVersionDto dto, CancellationToken ct) =>
        Ok(mapper.Detail(await flows.AddVersionAsync(OrgId, UserId, id, new AgentVersionDraft(ReadDefinition(dto.Definition), dto.Reason ?? string.Empty, dto.BaseVersion), ct)));

    [HttpPost("{id:guid}/activate")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<ActionResult<AgentFlowDetailDto>> Activate(Guid id, CancellationToken ct) => Ok(mapper.Detail(await flows.ActivateAsync(OrgId, UserId, id, ct)));

    [HttpPost("{id:guid}/pause")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<ActionResult<AgentFlowDetailDto>> Pause(Guid id, CancellationToken ct) => Ok(mapper.Detail(await flows.PauseAsync(OrgId, UserId, id, ct)));

    [HttpPost("{id:guid}/restore")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<AgentFlowDetailDto>> Restore(Guid id, [FromBody] RestoreAgentFlowDto dto, CancellationToken ct) =>
        Ok(mapper.Detail(await flows.RestoreAsync(OrgId, UserId, id, dto.Version, ct)));

    [HttpPost("{id:guid}/duplicate")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<AgentFlowDetailDto>> Duplicate(Guid id, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] DuplicateAgentFlowDto? dto, CancellationToken ct) =>
        Ok(mapper.Detail(await flows.DuplicateAsync(OrgId, UserId, id, dto?.Name, ct)));

    [HttpPost("{id:guid}/test")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [AiRateLimit]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<AgentTrialDto>> Try(Guid id, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TryAgentFlowDto? dto, CancellationToken ct) =>
        Ok(mapper.Trial(await trials.TryAsync(OrgId, UserId, id, dto?.SubjectId, ct)));

    [HttpPost("{id:guid}/run")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [AiRateLimit]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<AgentRunSummaryDto>> Run(Guid id, [FromBody] RunAgentFlowDto dto, CancellationToken ct) =>
        Ok(mapper.Summary(await runs.StartAsync(OrgId, UserId, id, dto.SubjectType ?? string.Empty, dto.SubjectId, ct)));

    private static AgentFlowDefinition ReadDefinition(JsonElement json)
    {
        try
        {
            return AgentFlowDefinition.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new DomainRuleException("agent_flow_definition_invalid", "AgentFlowDefinitionInvalid")
            {
                Extensions = new Dictionary<string, object?> { ["errors"] = new[] { new { path = ex.Path ?? "$", code = "definition.malformed" } } },
            };
        }
    }

    private static AgentAutonomy ReadAutonomy(string text) =>
        EnumNames.TryParseDefined<AgentAutonomy>(text, out var autonomy) ? autonomy : throw new DomainRuleException("agent_autonomy_invalid", "AgentAutonomyInvalid");

    private static List<Guid> ReadIds(JsonElement json)
    {
        try
        {
            return json.Deserialize<List<Guid>>() ?? [];
        }
        catch (JsonException)
        {
            throw new DomainRuleException("agent_flow_properties_invalid", "AgentFlowPropertiesInvalid");
        }
    }

    private static bool TryReadFilter<T>(string? text, out T? value)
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
