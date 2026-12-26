using System.Text;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Validation;
using Casazen.Web.Agents.DTOs;
using Casazen.Web.Agents.Mapping;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Agents.Controllers;

/// <summary>How the agents are doing, for the platform staff: codes, technical names and numbers. No content of a customer comes out of here.</summary>
[ApiController]
[Route("api/admin/agents")]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
[FeatureGate(FeatureFlags.StaffConsole)]
[FeatureGate(FeatureFlags.AgentObservability)]
[PrivateAnswer]
public sealed class AdminAgentsController(IAgentHealthService health, IAgentEvaluationService evaluations) : ControllerBase
{
    private const int MaxPageSize = 100;

    [HttpGet("health")]
    public async Task<ActionResult<AgentHealthDto>> Health([FromQuery] string? period, CancellationToken ct) =>
        TryPeriod(period, out var wanted) ? Ok(AgentObservabilityDtoMapper.Health(await health.GetAsync(wanted, ct))) : FilterInvalid();

    [HttpGet("runs")]
    public async Task<ActionResult<AgentHealthRunsDto>> Runs(
        [FromQuery] string? status, [FromQuery] string? period, CancellationToken ct, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        AgentRunSelection? selection = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!EnumNames.TryParseDefined<AgentRunSelection>(status, out var known))
                return FilterInvalid();
            selection = known;
        }

        return TryPeriod(period, out var wanted)
            ? Ok(AgentObservabilityDtoMapper.Runs(await health.RunsAsync(selection, wanted, Math.Max(page, 1), Math.Clamp(pageSize, 1, MaxPageSize), ct)))
            : FilterInvalid();
    }

    [HttpGet("versions/{flowId:guid}")]
    public async Task<ActionResult<IReadOnlyList<AgentVersionHealth>>> Versions(Guid flowId, CancellationToken ct) =>
        await health.VersionsAsync(flowId, ct) is { } versions
            ? Ok(versions)
            : throw new NotFoundException("The flow was not found") { Code = "agent_flow_not_found", MessageKey = "AgentFlowNotFound" };

    [HttpGet("evaluations")]
    public async Task<ActionResult<AgentEvaluationsDto>> Evaluations(CancellationToken ct) => Ok(AgentObservabilityDtoMapper.Evaluations(await evaluations.ListAsync(ct)));

    [HttpGet("evaluations/{id:guid}")]
    public async Task<ActionResult<AgentEvaluationDetailDto>> Evaluation(Guid id, CancellationToken ct) => Ok(AgentObservabilityDtoMapper.Detail(await evaluations.GetAsync(id, ct)));

    [HttpPost("evaluations")]
    [RequestSizeLimit(1_024)]
    [ProducesResponseType(typeof(AgentEvaluationDto), StatusCodes.Status202Accepted)]
    public async Task<ActionResult<AgentEvaluationDto>> StartEvaluation([FromBody] StartAgentEvaluationDto dto, CancellationToken ct) =>
        AgentEvaluationSelection.Parse(dto.Set) is { } selection
            ? Accepted(AgentObservabilityDtoMapper.Summary(await evaluations.StartAsync(selection, User.GetUserId() ?? string.Empty, ct)))
            : this.ApiProblem(StatusCodes.Status400BadRequest, "evaluation_set_unknown", "AgentEvaluationSetUnknown");

    [HttpPost("evaluations/{id:guid}/stop")]
    public async Task<ActionResult<AgentEvaluationDto>> StopEvaluation(Guid id, CancellationToken ct) => Ok(AgentObservabilityDtoMapper.Summary(await evaluations.StopAsync(id, ct)));

    /// <summary>The start codes of the rounds, separated by commas.</summary>
    [HttpGet("evaluations/compare")]
    public async Task<ActionResult<AgentEvaluationComparisonDto>> Compare([FromQuery] string? before, [FromQuery] string? after, CancellationToken ct) =>
        Codes(before) is { Length: > 0 } were && Codes(after) is { Length: > 0 } are
            ? Ok(AgentObservabilityDtoMapper.Comparison(await evaluations.CompareAsync(were, are, ct)))
            : FilterInvalid();

    /// <summary>The training cases that went right, one conversation for each line: requests and answers are invented.</summary>
    [HttpGet("evaluations/conversations")]
    [Produces("application/x-ndjson")]
    public async Task<FileContentResult> Conversations(CancellationToken ct) =>
        File(Encoding.UTF8.GetBytes(await evaluations.ExportAsync(ct)), "application/x-ndjson", "casazen-builder.jsonl");

    private static string[] Codes(string? written) => written?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).Take(MaxPageSize).ToArray() ?? [];

    private static bool TryPeriod(string? period, out AgentHealthPeriod wanted)
    {
        wanted = AgentHealthPeriod.Day;
        return string.IsNullOrWhiteSpace(period) || EnumNames.TryParseDefined(period, out wanted);
    }

    private ActionResult FilterInvalid() => this.ApiProblem(StatusCodes.Status400BadRequest, "agent_filter_invalid", "AgentFilterInvalid");
}
