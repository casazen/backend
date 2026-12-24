using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Cleaning.DTOs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Cleaning.Controllers;

[ApiController]
[Route("api/bookings/{bookingId:guid}/cleaning")]
[FeatureGate(FeatureFlags.DashboardTodayCards)]
[Authorize(Policy = CasazenPolicies.ServiceRequestWrite)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
public class BookingCleaningScheduleController(
    IBookingCleaningScheduleService schedules,
    IHostResourceLookup hostResources,
    IAuthorizationService authorizationService,
    IOrgContextResolver orgContextResolver) : ControllerBase
{
    [HttpGet("schedule")]
    [ProducesResponseType(typeof(BookingCleaningScheduleDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<BookingCleaningScheduleDto>> Get(
        Guid bookingId, [FromQuery] DateTime? start, CancellationToken cancellationToken)
    {
        var access = await AuthorizeAsync(bookingId, cancellationToken);
        if (access.Result is not null)
            return access.Result;

        Response.Headers.CacheControl = "private, no-store";
        return Ok(BookingCleaningScheduleDto.From(await schedules.GetAsync(access.OrgId, bookingId, start, cancellationToken)));
    }

    [HttpPut("schedule")]
    [ProducesResponseType(typeof(BookingCleaningMoveDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<BookingCleaningMoveDto>> Move(
        Guid bookingId, [FromBody] MoveBookingCleaningRequest request, CancellationToken cancellationToken)
    {
        if (User.GetUserId() is not { Length: > 0 } userId)
            return Unauthorized();

        var access = await AuthorizeAsync(bookingId, cancellationToken);
        if (access.Result is not null)
            return access.Result;

        return Ok(BookingCleaningMoveDto.From(
            await schedules.MoveAsync(access.OrgId, bookingId, request.Start!.Value, userId, cancellationToken)));
    }

    [HttpPost("cancel")]
    [ProducesResponseType(typeof(BookingCleaningCancelDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<BookingCleaningCancelDto>> Cancel(
        Guid bookingId, [FromBody] CancelBookingCleaningRequest request, CancellationToken cancellationToken)
    {
        if (User.GetUserId() is not { Length: > 0 } userId)
            return Unauthorized();

        var access = await AuthorizeAsync(bookingId, cancellationToken);
        if (access.Result is not null)
            return access.Result;

        return Ok(BookingCleaningCancelDto.From(
            await schedules.CancelAsync(access.OrgId, bookingId, request.Reason!, userId, cancellationToken)));
    }

    [HttpPost("own")]
    [ProducesResponseType(typeof(BookingCleaningSelfPlanDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<BookingCleaningSelfPlanDto>> PlanOwn(
        Guid bookingId, [FromBody] PlanOwnCleaningRequest request, CancellationToken cancellationToken)
    {
        if (User.GetUserId() is not { Length: > 0 } userId)
            return Unauthorized();

        var access = await AuthorizeAsync(bookingId, cancellationToken);
        if (access.Result is not null)
            return access.Result;

        return Ok(BookingCleaningSelfPlanDto.From(
            await schedules.PlanOwnAsync(access.OrgId, bookingId, request.Start, request.Notes, userId, cancellationToken)));
    }

    private Task<BookingCleaningAccess> AuthorizeAsync(Guid bookingId, CancellationToken cancellationToken) =>
        BookingCleaningAccess.AuthorizeAsync(
            this, bookingId, hostResources, authorizationService, orgContextResolver, cancellationToken);
}
