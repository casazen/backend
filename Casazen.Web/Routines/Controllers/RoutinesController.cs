using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Infrastructure.Routines.Services;
using Casazen.Infrastructure.Services;
using Casazen.Core.Models;
using Casazen.Core.Multitenancy;
using Casazen.Core.Routines.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Validation;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.Routines;
using Casazen.Web.Routines.DTOs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// The automation routines of the host (E01/F04/US01/T03, NF-21, DEB-06, ADR-022): the list, one routine, the changes (create, change, delete, switch
/// on and off, switch test mode), the log of a routine, the simulation of an event and the catalog of the actions. The endpoints the routines page calls.
/// </summary>
/// <remarks>
/// <para><b>Behind <c>Features:Routines</c></b>: 404 while it is off, before authentication.</para>
/// <para><b>Policies.</b> The class carries <see cref="CasazenPolicies.PropertyRead"/>; the actions that change something, and the simulation (which reads
/// a booking of the org), add <see cref="CasazenPolicies.PropertyWrite"/> <b>and</b> need a scope over the whole org: a routine acts on every property
/// of the org, so a collaborator limited to some properties gets 403 <c>routines_need_org_scope</c> on them. A routine belongs to no property, so for the
/// same caller the reads show none of them (an empty list, 404 for one routine and for its log), as an item of the org does in every restricted scope.</para>
/// <para><b>Errors.</b> 404 <c>routine_not_found</c> (also for a routine of another org); 409 <c>routine_limit_reached</c>; 422
/// <c>routine_name_invalid</c>, <c>routine_event_type_invalid</c>, <c>routine_event_not_available</c>, <c>routine_event_config_invalid</c>,
/// <c>routine_condition_invalid</c> (with <c>errors</c>), <c>routine_actions_invalid</c>, <c>routine_action_config_invalid</c>,
/// <c>routine_action_not_available</c> (an active routine outside test mode holds an action that cannot run: <c>actions</c> names them),
/// <c>routine_payload_invalid</c>. The answers are private and never cached; no name, text or condition is ever logged.</para>
/// </remarks>
[ApiController]
[Route("api/routines")]
[FeatureGate(FeatureFlags.Routines)]
[Authorize(Policy = CasazenPolicies.PropertyRead)]
[PrivateAnswer]
public sealed class RoutinesController(
    IRoutineManagementService routines,
    IRoutineService engine,
    IFeatureFlags featureFlags,
    ITenantContext tenantContext,
    IHostScopeResolver hostScopeResolver,
    IAuthorizationService authorization,
    ILogger<RoutinesController> logger,
    IAgentRoutineFlows? agentFlows = null) : ControllerBase
{
    private const int MaxBodyBytes = 131072;
    private const int MaxConversationBytes = 32768;

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<RoutineDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<RoutineDto>>> List(CancellationToken cancellationToken)
    {
        var scope = await ResolveScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;

        if (!scope.Value!.IsOrgWide)
            return Ok(Array.Empty<RoutineDto>());

        var all = await routines.ListAsync(scope.Value.OrgId, cancellationToken);
        return Ok(all.Select(RoutineDto.From).ToList());
    }

    [HttpGet("actions")]
    [ProducesResponseType(typeof(IReadOnlyList<RoutineActionCatalogItemDto>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<RoutineActionCatalogItemDto>> Actions() =>
        Ok(RoutineActionCatalog.All(featureFlags).Select(RoutineActionCatalogItemDto.From).ToList());

    [HttpPost("suggest-action")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [AiRateLimit]
    [RequestSizeLimit(4096)]
    public async Task<ActionResult<RoutineActionSuggestion>> SuggestAction(
        RoutineInstructionDto dto, [FromServices] IAiProvider ai, CancellationToken cancellationToken)
    {
        var scope = await ResolveWriterScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;

        var instruction = ServiceRequestAssistPrompt.CleanText(dto.Instruction);
        if (instruction.Length == 0)
            return Ok(new RoutineActionSuggestion(null));

        var request = new AiRequest(instruction, [], """
            Match the user's description to exactly one CasaZen operation.
            CreateCleaningRequest schedules cleaning with the property's configured cleaner.
            RequestReview invites an eligible guest to leave a review.
            Answer with the exact operation name only. Answer NONE if the request is ambiguous,
            includes other operations, conditions or delays, or cannot be fulfilled by that operation alone.
            """, Temperature: 0, MaxCompletionTokens: 32);
        var cacheKey = $"routine-action:{scope.Value!.OrgId:N}:{ServiceRequestAssistPrompt.CacheKey(request)}";
        var answer = await ai.GenerateAsync(request, AiModelTier.Economy, cacheKey, cancellationToken);
        if (!answer.ProviderConfigured)
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        var type = answer.Content?.Trim() switch
        {
            nameof(RoutineActionType.CreateCleaningRequest) => RoutineActionType.CreateCleaningRequest,
            nameof(RoutineActionType.RequestReview) => RoutineActionType.RequestReview,
            _ => (RoutineActionType?)null,
        };
        return Ok(new RoutineActionSuggestion(type is { } action && RoutineActionCatalog.IsAvailable(action, featureFlags)
            ? action.ToString()
            : null));
    }

    [HttpPost("draft")]
    [FeatureGate(FeatureFlags.DashboardTodayCards)]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [AiRateLimit]
    [RequestSizeLimit(4096)]
    [ProducesResponseType(typeof(RoutineDraftDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<RoutineDraftDto>> Draft(
        RoutineInstructionDto dto, [FromServices] IAiProvider ai, CancellationToken cancellationToken)
    {
        var scope = await ResolveWriterScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;

        var instruction = ServiceRequestAssistPrompt.CleanText(dto.Instruction);
        if (instruction.Length == 0)
            return Ok(RoutineDraftDto.Empty);

        var request = RoutineDraftPrompt.Build(instruction);
        var cacheKey = $"routine-draft:{scope.Value!.OrgId:N}:{ServiceRequestAssistPrompt.CacheKey(request)}";
        var answer = await ai.GenerateAsync(request, AiModelTier.Economy, cacheKey, cancellationToken);
        if (!answer.ProviderConfigured)
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        var draft = RoutineDraftPrompt.Parse(answer.Content);
        var action = draft.Action is { } type && RoutineActionCatalog.IsAvailable(type, featureFlags) ? type.ToString() : null;
        return Ok(new RoutineDraftDto(draft.Event?.ToString(), draft.Days, action, draft.MinNights, draft.MinGuests, draft.DirectOnly, draft.WaitDays));
    }

    [HttpPost("proposals")]
    [FeatureGate(FeatureFlags.RoutineProposals)]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [AiRateLimit]
    [RequestSizeLimit(MaxConversationBytes)]
    [ProducesResponseType(typeof(RoutineProposalDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<RoutineProposalDto>> Propose(
        RoutineConversationDto dto, [FromServices] IRoutineProposalService proposals, CancellationToken cancellationToken)
    {
        var scope = await ResolveWriterScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;

        var proposal = await proposals.ProposeAsync(scope.Value!.OrgId, dto.ToTurns(), cancellationToken);
        return proposal is null ? StatusCode(StatusCodes.Status503ServiceUnavailable) : Ok(RoutineProposalDto.From(proposal));
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(RoutineDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RoutineDto>> Get(Guid id, CancellationToken cancellationToken)
    {
        var scope = await ResolveScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;

        if (!scope.Value!.IsOrgWide)
            return RoutineNotFound();

        return Ok(RoutineDto.From(await routines.GetAsync(scope.Value.OrgId, id, cancellationToken)));
    }

    /// <summary>
    /// Creates a routine: off and not in test mode unless the body says so. 422 for what is not valid (<c>routine_name_invalid</c>…), 409
    /// <c>routine_limit_reached</c> at 50 routines.
    /// </summary>
    [HttpPost]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [RequestSizeLimit(MaxBodyBytes)]
    [ProducesResponseType(typeof(RoutineDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RoutineDto>> Create([FromBody] CreateRoutineDto dto, CancellationToken cancellationToken)
    {
        var scope = await ResolveWriterScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;

        if (await RefuseStayChangesAsync(NamesStayChange(dto.Actions)) is { } refused)
            return refused;

        var routine = await routines.CreateAsync(scope.Value!.OrgId, dto.ToCommand() with { CreatedByUserId = User.GetUserId() }, cancellationToken);

        logger.LogInformation("User {UserId} created routine {RoutineId}", User.GetUserId(), routine.Id);
        return CreatedAtAction(nameof(Get), new { id = routine.Id }, RoutineDto.From(routine));
    }

    [HttpPut("{id:guid}")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [RequestSizeLimit(MaxBodyBytes)]
    [ProducesResponseType(typeof(RoutineDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RoutineDto>> Update(Guid id, [FromBody] UpdateRoutineDto dto, CancellationToken cancellationToken)
    {
        var scope = await ResolveWriterScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;

        if (await RefuseStayChangesAsync(NamesStayChange(dto.Actions) || AppliesStayChange(await routines.GetAsync(scope.Value!.OrgId, id, cancellationToken))) is { } refused)
            return refused;

        await EnsureEditableAsync(scope.Value!.OrgId, id, cancellationToken);
        var routine = await routines.UpdateAsync(scope.Value!.OrgId, id, dto.ToCommand(), cancellationToken);

        logger.LogInformation("User {UserId} changed routine {RoutineId}", User.GetUserId(), id);
        return Ok(RoutineDto.From(routine));
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var scope = await ResolveWriterScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;

        await EnsureEditableAsync(scope.Value!.OrgId, id, cancellationToken);
        await routines.DeleteAsync(scope.Value!.OrgId, id, cancellationToken);

        logger.LogInformation("User {UserId} deleted routine {RoutineId}", User.GetUserId(), id);
        return NoContent();
    }

    [HttpPut("{id:guid}/active")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [ProducesResponseType(typeof(RoutineDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RoutineDto>> SetActive(Guid id, [FromBody] SetRoutineActiveDto dto, CancellationToken cancellationToken)
    {
        var scope = await ResolveWriterScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;

        if (dto.Active == true && await RefuseStayChangesAsync(AppliesStayChange(await routines.GetAsync(scope.Value!.OrgId, id, cancellationToken))) is { } refused)
            return refused;

        await EnsureEditableAsync(scope.Value!.OrgId, id, cancellationToken);
        var routine = await routines.SetActiveAsync(scope.Value!.OrgId, id, dto.Active!.Value, cancellationToken);

        logger.LogInformation("User {UserId} switched routine {RoutineId} {State}", User.GetUserId(), id, routine.Active ? "on" : "off");
        return Ok(RoutineDto.From(routine));
    }

    [HttpPut("{id:guid}/test-mode")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [ProducesResponseType(typeof(RoutineDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RoutineDto>> SetTestMode(Guid id, [FromBody] SetRoutineTestModeDto dto, CancellationToken cancellationToken)
    {
        var scope = await ResolveWriterScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;

        if (dto.TestMode == false && await RefuseStayChangesAsync(AppliesStayChange(await routines.GetAsync(scope.Value!.OrgId, id, cancellationToken))) is { } refused)
            return refused;

        await EnsureEditableAsync(scope.Value!.OrgId, id, cancellationToken);
        var routine = await routines.SetTestModeAsync(scope.Value!.OrgId, id, dto.TestMode!.Value, cancellationToken);

        logger.LogInformation("User {UserId} switched test mode of routine {RoutineId} {State}", User.GetUserId(), id, routine.TestMode ? "on" : "off");
        return Ok(RoutineDto.From(routine));
    }

    [HttpGet("{id:guid}/executions")]
    [ProducesResponseType(typeof(IReadOnlyList<RoutineExecutionDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<RoutineExecutionDto>>> Executions(
        Guid id,
        CancellationToken cancellationToken,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = RoutineLimits.DefaultExecutionsPageSize)
    {
        var scope = await ResolveScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;

        if (!scope.Value!.IsOrgWide)
            return RoutineNotFound();

        var result = await routines.ListExecutionsAsync(scope.Value.OrgId, id, page, pageSize, cancellationToken);

        Response.Headers["X-Total-Count"] = result.TotalCount.ToString(CultureInfo.InvariantCulture);
        return Ok(result.Items.Select(RoutineExecutionDto.From).ToList());
    }

    /// <summary>Asks for the cleaning of one stay at once, for a cleaning routine that is on: the event that would have asked for it has already passed.</summary>
    [HttpPost("{id:guid}/start")]
    [FeatureGate(FeatureFlags.DashboardTodayCards)]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [ProducesResponseType(typeof(RoutineStartResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<RoutineStartResultDto>> Start(
        Guid id, [FromBody] StartRoutineDto dto, [FromServices] ICleaningAutomationService cleanings, CancellationToken cancellationToken)
    {
        var scope = await ResolveWriterScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;

        var routine = await routines.GetAsync(scope.Value!.OrgId, id, cancellationToken);
        if (!routine.Active || routine.TestMode
            || !RoutineAction.TryParseList(routine.ActionsJson, out var actions) || actions is not [{ Type: RoutineActionType.CreateCleaningRequest }])
            return this.ApiProblem(StatusCodes.Status409Conflict, HostAutomationCodes.NotActive, "HostAutomationNotActive");

        var result = await cleanings.CreateForStayAsync(scope.Value.OrgId, dto.BookingId!.Value, cancellationToken);
        return Ok(new RoutineStartResultDto(
            result.Outcome is CleaningAutomationOutcome.Created or CleaningAutomationOutcome.AlreadyCreated or CleaningAutomationOutcome.AlreadyPlanned,
            result.Outcome.ToString(), result.Code));
    }

    [HttpPost("{id:guid}/simulate")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [RequestSizeLimit(MaxBodyBytes)]
    [ProducesResponseType(typeof(RoutineSimulationResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RoutineSimulationResult>> Simulate(Guid id, [FromBody] JsonElement samplePayload, CancellationToken cancellationToken)
    {
        var scope = await ResolveWriterScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;

        if (samplePayload.ValueKind != JsonValueKind.Object)
            return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, RoutineCodes.SimulationPayloadInvalid, "RoutinePayloadInvalid");

        return Ok(await engine.SimulateAsync(scope.Value!.OrgId, id, samplePayload, cancellationToken));
    }

    private async Task<(HostScope? Value, ObjectResult? Problem)> ResolveScopeAsync(CancellationToken cancellationToken)
    {
        var orgId = tenantContext.OrgId ?? Guid.Empty;
        if (orgId == Guid.Empty)
        {
            return (null, this.ApiProblem(
                StatusCodes.Status401Unauthorized,
                ProblemCodes.Unauthorized,
                "OrgContextRequired"));
        }

        var scope = await hostScopeResolver.ResolveHostScopeAsync(User, orgId, cancellationToken);
        return scope is null
            ? (null, this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden"))
            : (scope, null);
    }

    private async Task<(HostScope? Value, ObjectResult? Problem)> ResolveWriterScopeAsync(CancellationToken cancellationToken)
    {
        var scope = await ResolveScopeAsync(cancellationToken);
        if (scope.Problem is not null || scope.Value!.IsOrgWide)
            return scope;

        return (null, this.ApiProblem(StatusCodes.Status403Forbidden, RoutineCodes.NeedsOrgScope, "RoutineNeedsOrgScope"));
    }

    private Task EnsureEditableAsync(Guid orgId, Guid id, CancellationToken cancellationToken) =>
        agentFlows?.EnsureEditableAsync(orgId, User.GetUserId() ?? string.Empty, id, cancellationToken) ?? Task.CompletedTask;

    // The step moves money (a refund, a payment link) with nobody watching: only who may handle payments decides that it runs.
    private async Task<ObjectResult?> RefuseStayChangesAsync(bool applies) =>
        applies && !(await authorization.AuthorizeAsync(User, CasazenPolicies.PaymentWrite)).Succeeded
            ? this.ApiProblem(StatusCodes.Status403Forbidden, RoutineCodes.NeedsPaymentPermission, "RoutineNeedsPaymentPermission")
            : null;

    private static bool NamesStayChange(IReadOnlyList<RoutineActionDto?>? actions) =>
        actions?.Any(action => EnumNames.TryParseDefined<RoutineActionType>(action?.Type, out var type) && type == RoutineActionType.ApplyStayChange) == true;

    private static bool AppliesStayChange(Routine routine) =>
        RoutineAction.TryParseList(routine.ActionsJson, out var actions) && actions.Any(action => action.Type == RoutineActionType.ApplyStayChange);

    private ObjectResult RoutineNotFound() =>
        this.ApiProblem(StatusCodes.Status404NotFound, RoutineCodes.NotFound, "RoutineNotFound");
}
