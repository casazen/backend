using System.ComponentModel.DataAnnotations;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.Supplier;
using Casazen.Web.Infrastructure;
using Casazen.Web.Suppliers.Mapping;
using Casazen.Web.Suppliers.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// The supplier's agenda (SP-03): weekly working hours, time off, blocks and extra openings, the rules (buffer, jobs a day,
/// notice, horizon, slot step) and the calendar that puts them together with the requests. Every route is scoped to the
/// caller's own supplier org (its supplier link, never a value of the request): a time off or a block of another supplier is
/// 404. Not behind a feature flag. The per-day override (<c>GET/PUT api/supplier/availability</c>) and the calendar sync
/// (<c>api/supplier/calendar/status|ical|sync</c>, and the unlink <c>DELETE api/supplier/calendar/ical</c> of SP-03b) are in
/// <see cref="SupplierProfileController"/>. Context <c>docs/documentazione-tecnica.md#12-marketplace-fornitori-e-interventi</c>.
/// </summary>
/// <remarks>
/// Errors: 404 <c>not_found</c> when the caller has no linked supplier org, <c>supplier_time_off_not_found</c> and
/// <c>supplier_block_not_found</c>; 400 <c>validation_error</c> for a malformed body and for a calendar range that is
/// reversed, longer than 62 days or at an end of the calendar; 422 <c>supplier_hours_invalid</c>, <c>supplier_time_off_invalid</c>,
/// <c>supplier_block_invalid</c> and <c>supplier_rules_invalid</c> (with <c>fields</c>: the names of the fields at fault),
/// <c>supplier_time_off_limit_reached</c> and <c>supplier_block_limit_reached</c>.
/// </remarks>
[ApiController]
[Route("api/supplier")]
[Authorize(Policy = CasazenPolicies.Supplier)]
[SupplierDelegable]
public class SupplierAgendaController(
    ISupplierAgendaService agenda,
    ISupplierOrgContextResolver supplierOrgContextResolver,
    TimeProvider? timeProvider = null) : ControllerBase
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    [HttpGet("availability/hours")]
    [ProducesResponseType(typeof(SupplierHoursDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SupplierHoursDto>> GetHours(CancellationToken cancellationToken) =>
        await RunAsync(
            async orgId => Ok(SupplierAgendaMapper.ToDto(await agenda.GetHoursAsync(orgId, cancellationToken))),
            cancellationToken);

    [HttpPut("availability/hours")]
    [ProducesResponseType(typeof(SupplierHoursDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SupplierHoursDto>> ReplaceHours(
        [FromBody] SaveSupplierHoursRequest request,
        CancellationToken cancellationToken) =>
        await RunAsync(
            async orgId => Ok(SupplierAgendaMapper.ToDto(
                await agenda.ReplaceHoursAsync(orgId, SupplierAgendaMapper.ToInput(request), cancellationToken))),
            cancellationToken);

    [HttpGet("availability/time-off")]
    [ProducesResponseType(typeof(SupplierTimeOffListResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SupplierTimeOffListResponse>> ListTimeOff(
        [FromServices] ISupplierDelegationContext delegation,
        CancellationToken cancellationToken) =>
        await RunAsync(
            async orgId =>
            {
                var items = await agenda.ListTimeOffAsync(orgId, cancellationToken);
                var dtos = items.Select(entry => SupplierAgendaMapper.ToDto(entry)).ToList();
                if (delegation.Grant is not null)
                    SupplierDelegatedViews.HideLabels(dtos);
                return Ok(new SupplierTimeOffListResponse { Items = dtos, Total = items.Count });
            },
            cancellationToken);

    [HttpPost("availability/time-off")]
    [ProducesResponseType(typeof(SupplierTimeOffDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SupplierTimeOffDto>> AddTimeOff(
        [FromBody] CreateSupplierTimeOffRequest request,
        CancellationToken cancellationToken) =>
        await RunAsync(
            async orgId =>
            {
                var entry = await agenda.AddTimeOffAsync(orgId, SupplierAgendaMapper.ToInput(request), cancellationToken);
                return Created($"/api/supplier/availability/time-off/{entry.Id}", SupplierAgendaMapper.ToDto(entry));
            },
            cancellationToken);

    [HttpDelete("availability/time-off/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteTimeOff(Guid id, CancellationToken cancellationToken) =>
        await RunAsync(
            async orgId =>
            {
                await agenda.DeleteTimeOffAsync(orgId, id, cancellationToken);
                return NoContent();
            },
            cancellationToken);

    [HttpGet("availability/blocks")]
    [ProducesResponseType(typeof(SupplierBlockListResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SupplierBlockListResponse>> ListBlocks(
        [FromServices] ISupplierDelegationContext delegation,
        CancellationToken cancellationToken) =>
        await RunAsync(
            async orgId =>
            {
                var items = await agenda.ListBlocksAsync(orgId, cancellationToken);
                var dtos = items.Select(window => SupplierAgendaMapper.ToDto(window)).ToList();
                if (delegation.Grant is not null)
                    SupplierDelegatedViews.HideLabels(dtos);
                return Ok(new SupplierBlockListResponse { Items = dtos, Total = items.Count });
            },
            cancellationToken);

    [HttpPost("availability/blocks")]
    [ProducesResponseType(typeof(SupplierBlockDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SupplierBlockDto>> AddBlock(
        [FromBody] CreateSupplierBlockRequest request,
        CancellationToken cancellationToken) =>
        await RunAsync(
            async orgId =>
            {
                var window = await agenda.AddBlockAsync(orgId, SupplierAgendaMapper.ToInput(request), cancellationToken);
                return Created($"/api/supplier/availability/blocks/{window.Id}", SupplierAgendaMapper.ToDto(window));
            },
            cancellationToken);

    [HttpDelete("availability/blocks/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteBlock(Guid id, CancellationToken cancellationToken) =>
        await RunAsync(
            async orgId =>
            {
                await agenda.DeleteBlockAsync(orgId, id, cancellationToken);
                return NoContent();
            },
            cancellationToken);

    [HttpGet("availability/rules")]
    [ProducesResponseType(typeof(SupplierRulesDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SupplierRulesDto>> GetRules(CancellationToken cancellationToken) =>
        await RunAsync(
            async orgId => Ok(SupplierAgendaMapper.ToDto(await agenda.GetRulesAsync(orgId, cancellationToken))),
            cancellationToken);

    [HttpPut("availability/rules")]
    [ProducesResponseType(typeof(SupplierRulesDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SupplierRulesDto>> ReplaceRules(
        [FromBody] SaveSupplierRulesRequest request,
        CancellationToken cancellationToken) =>
        await RunAsync(
            async orgId => Ok(SupplierAgendaMapper.ToDto(
                await agenda.ReplaceRulesAsync(orgId, SupplierAgendaMapper.ToInput(request), cancellationToken))),
            cancellationToken);

    /// <summary>
    /// The urgent settings: whether the supplier accepts urgent requests (today and tomorrow, 30 minutes of notice), the window of the
    /// day they are accepted in (07:00 to 22:00 by default, outside the working hours too) and its default surcharge in euro cents.
    /// Off, with no surcharge, while the supplier never saved them (a read writes nothing).
    /// </summary>
    [HttpGet("availability/urgent")]
    [ProducesResponseType(typeof(SupplierUrgentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SupplierUrgentDto>> GetUrgent(CancellationToken cancellationToken) =>
        await RunAsync(
            async orgId => Ok(SupplierAgendaMapper.ToDto(await agenda.GetUrgentAsync(orgId, cancellationToken))),
            cancellationToken);

    [HttpPut("availability/urgent")]
    [ProducesResponseType(typeof(SupplierUrgentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SupplierUrgentDto>> ReplaceUrgent(
        [FromBody] SaveSupplierUrgentRequest request,
        CancellationToken cancellationToken) =>
        await RunAsync(
            async orgId => Ok(SupplierAgendaMapper.ToDto(
                await agenda.ReplaceUrgentAsync(orgId, SupplierAgendaMapper.ToInput(request), cancellationToken))),
            cancellationToken);

    /// <summary>
    /// What the supplier's calendar shows from <paramref name="from"/> to <paramref name="to"/> (Europe/Rome days, both
    /// included; today and the next 30 days when left out; at most 62 days): the weekly working hours, the days closed (by
    /// hand or by the calendar feed), the time off, the blocks, extra openings and engagements that touch the range, and the
    /// requests of the supplier (SP-04): one with a time carries its <c>startUtc</c> and <c>endUtc</c> and falls on the
    /// Europe/Rome day of its start, one without is a whole-day item on the check-out day of its stay; a rejected or cancelled
    /// request is not listed. 400 <c>validation_error</c> for a range that is reversed, longer than 62 days or at an end of the
    /// calendar (<c>0001-01-01</c>, <c>9999-12-31</c>).
    /// </summary>
    [HttpGet("calendar")]
    [ProducesResponseType(typeof(SupplierCalendarDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SupplierCalendarDto>> GetCalendar(
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        [FromServices] ISupplierDelegationContext delegation,
        [FromServices] Casazen.Core.Suppliers.Contracts.ISupplierDelegationService delegationService,
        CancellationToken cancellationToken)
    {
        var (rangeFrom, rangeTo, problem) = ResolveRange(from, to);
        if (problem is not null)
            return problem;

        return await RunAsync(
            async orgId =>
            {
                var calendar = SupplierAgendaMapper.ToDto(await agenda.GetCalendarAsync(orgId, rangeFrom, rangeTo, cancellationToken));
                if (delegation.Grant is { } grant)
                {
                    var agencyRequests = await delegationService.AgencyRequestIdsAsync(
                        grant, calendar.Requests.Select(request => request.Id).ToList(), cancellationToken);
                    SupplierDelegatedViews.Redact(calendar, agencyRequests);
                }
                return Ok(calendar);
            },
            cancellationToken);
    }

    /// <summary>
    /// The jobs to come that have something wrong, from <paramref name="from"/> to <paramref name="to"/> (Europe/Rome days, both
    /// included; today and the next 30 days when left out; at most 62 days), each with its conflicts and, for a request still
    /// waiting for an answer, a time to propose instead (SP-03b). The rules are the slot planner's own, so a conflict is a time the
    /// planner would not offer: <c>time_off</c>, <c>overlap</c>, <c>external</c> and <c>block</c> are danger, <c>day_off</c>,
    /// <c>outside_hours</c>, <c>day_full</c> and <c>buffer</c> are warning. A read: nothing is refused or changed, the supplier decides
    /// (a request outside the published hours is still a request). Only codes, ids and instants: the texts are the frontend's. The
    /// jobs checked are the requests with hours that have not started, <c>Richiesto</c>, <c>PresoInCarico</c> or <c>InCorso</c>; the
    /// ones with no conflict are not listed. 400 <c>validation_error</c> for a range that is reversed, longer than 62 days, or starts
    /// more than a year ago or ends more than ten years from today; 404 <c>not_found</c> when the caller has no linked supplier org
    /// (nothing is provisioned).
    /// </summary>
    [HttpGet("calendar/conflicts")]
    [ProducesResponseType(typeof(SupplierConflictsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SupplierConflictsResponse>> GetConflicts(
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        [FromServices] ISupplierConflictService conflicts,
        CancellationToken cancellationToken)
    {
        // Only jobs to come are checked and the planner looks days ahead of the range: dates that are not near today are refused
        // before any arithmetic on days, so that no made-up date (0001-01-01, 9999-12-31) can overflow it.
        var today = _clock.TodayInRomeAsDateOnly();
        var earliest = today.AddYears(-SupplierAgendaLimits.ConflictsMaxYearsBack);
        var latest = today.AddYears(SupplierAgendaLimits.ConflictsMaxYearsAhead);
        var asked = from ?? today;
        if (asked < earliest || asked > latest || (to is { } last && (last < earliest || last > latest)))
        {
            return this.ApiProblem(
                StatusCodes.Status400BadRequest,
                ProblemCodes.ValidationError,
                "SupplierConflictsRangeOutOfBounds",
                SupplierAgendaLimits.ConflictsMaxYearsBack,
                SupplierAgendaLimits.ConflictsMaxYearsAhead);
        }

        var (rangeFrom, rangeTo, problem) = ResolveRange(from, to);
        if (problem is not null)
            return problem;

        return await RunAsync(
            async orgId => Ok(SupplierAgendaReadsMapper.ToDto(
                await conflicts.GetConflictsAsync(orgId, rangeFrom, rangeTo, cancellationToken))),
            cancellationToken);
    }

    /// <summary>
    /// The preview "how customers see you" (SP-03b): the free slots of one of the supplier's own services, in the shape of the
    /// public page (<c>days</c> with their slots in UTC and Rome time, <c>bookableUntil</c>, 1 to 62 <c>days</c>, 14 when left out),
    /// computed by the same planner and cut the same way, <b>but</b> for the supplier alone: never cached
    /// (<c>Cache-Control: private, no-store</c>), a draft or paused service and a supplier that is not active are previewed too, and
    /// the public feature flag <c>SupplierShowcaseBooking</c> does not apply (it answers with every flag off). With <c>comune</c>
    /// (an ISTAT code or a name) it also says whether it is one of the supplier's zones (<c>coverage.outcome</c> <c>inside</c> or
    /// <c>outside</c>, decision D10: the postal code does not decide). With <c>urgent=true</c> (SP-04c) the preview of the urgent slots,
    /// from the same planner as the public page: today and tomorrow, in the urgent window, 30 minutes from now, and no day at all
    /// while the service or the supplier does not accept urgent requests. 400 <c>validation_error</c> for a missing service or
    /// <c>days</c> outside 1 to 62; 404 <c>supplier_service_not_found</c> for a service that is not this supplier's (another's and
    /// deleted answer the same).
    /// </summary>
    [HttpGet("preview/slots")]
    [ProducesResponseType(typeof(SupplierSlotPreviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SupplierSlotPreviewResponse>> GetPreviewSlots(
        [FromQuery] Guid? service,
        [FromQuery] DateOnly? from,
        [FromQuery] int? days,
        [FromQuery, MaxLength(PublicShowcaseLimits.QuoteComuneMaxLength)] string? comune,
        [FromQuery] bool? urgent,
        [FromServices] ISupplierSlotPreviewService preview,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";

        if (service is null || service == Guid.Empty)
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "SupplierSlotsServiceRequired");
        if (days is < 1 or > PublicShowcaseLimits.SlotsMaxDays)
            return this.ApiProblem(
                StatusCodes.Status400BadRequest,
                ProblemCodes.ValidationError,
                "SupplierSlotsDaysInvalid",
                PublicShowcaseLimits.SlotsMaxDays);

        return await RunAsync(
            async orgId => Ok(SupplierAgendaReadsMapper.ToDto(
                await preview.GetAsync(orgId, service.Value, from, days, comune, urgent ?? false, cancellationToken))),
            cancellationToken);
    }

    /// <summary>
    /// The days a calendar or conflicts read is about: <paramref name="from"/> (today when left out) to <paramref name="to"/> (the
    /// default length after the first day when left out), and the 400 for a range the agenda does not answer
    /// (<see cref="SupplierAgendaRange"/>: reversed, longer than the calendar answers, or at an end of the calendar), <c>null</c> when
    /// it is fine. Checked before any arithmetic on the days: a made-up date is a 400, never an overflow.
    /// </summary>
    private (DateOnly From, DateOnly To, ActionResult? Problem) ResolveRange(DateOnly? from, DateOnly? to)
    {
        var rangeFrom = from ?? _clock.TodayInRomeAsDateOnly();
        var rangeTo = to ?? (SupplierAgendaRange.IsRepresentable(rangeFrom)
            ? rangeFrom.AddDays(SupplierAgendaLimits.DefaultCalendarDays - 1)
            : rangeFrom);

        ActionResult? problem = SupplierAgendaRange.Check(rangeFrom, rangeTo, SupplierAgendaLimits.MaxCalendarDays) switch
        {
            SupplierRangeProblem.OutOfBounds => this.ApiProblem(
                StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "SupplierAvailabilityRangeOutOfBounds"),
            SupplierRangeProblem.Reversed => this.ApiProblem(
                StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "SupplierAvailabilityRangeInvalid"),
            SupplierRangeProblem.TooLong => this.ApiProblem(
                StatusCodes.Status400BadRequest,
                ProblemCodes.ValidationError,
                "SupplierAvailabilityRangeTooLong",
                SupplierAgendaLimits.MaxCalendarDays),
            _ => null,
        };

        return (rangeFrom, rangeTo, problem);
    }

    /// <summary>
    /// Runs <paramref name="action"/> for the caller's linked supplier org. The org comes only from the caller's own supplier
    /// link (<see cref="ISupplierOrgContextResolver.GetLinkedSupplierOrgIdAsync"/>): the agenda never provisions a supplier
    /// org, it is business data. A rule of the agenda that names its fields is answered with them (<c>fields</c>).
    /// </summary>
    private async Task<ActionResult> RunAsync(Func<Guid, Task<ActionResult>> action, CancellationToken cancellationToken)
    {
        var orgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        if (orgId is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "SupplierProfileNotFound");

        try
        {
            return await action(orgId.Value);
        }
        catch (SupplierAgendaRuleException ex)
        {
            var problem = ApiProblemDetails.Create(
                HttpContext, StatusCodes.Status422UnprocessableEntity, ex.Code, ex.MessageKey, ex.MessageArgs);
            problem.Extensions["fields"] = ex.Fields;
            return new ObjectResult(problem)
            {
                StatusCode = StatusCodes.Status422UnprocessableEntity,
                ContentTypes = { ApiProblemDetails.ContentType },
            };
        }
    }
}
