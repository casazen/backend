using Casazen.Core.Authorization;
using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Authorization.Support;
using Casazen.Web.Bookings.DTOs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Bookings.Controllers;

[ApiController]
[Route("api/bookings/{id:guid}")]
[Authorize(Policy = CasazenPolicies.BookingWrite)]
[FeatureGate(FeatureFlags.PlannerDragMove)]
public sealed class BookingMoveController(
    IHostResourceLookup resources,
    IAuthorizationService authorization,
    IOrgContextResolver orgs,
    IHostScopeResolver scopes,
    IBookingMoveService moves,
    ILogger<BookingMoveController> logger) : ControllerBase
{
    [HttpGet("move-targets")]
    [ProducesResponseType(typeof(BookingMoveOptionsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Targets(Guid id, CancellationToken ct)
    {
        var check = await this.BookingAsync(resources, authorization, id, BookingOperations.Write, ct);
        if (check.Denied is not null) return check.Denied;
        if (await this.HostScopeAsync(orgs, scopes, ct) is not { } scope || scope.OrgId != check.Resource!.OrgId)
            return this.ApiProblem(StatusCodes.Status404NotFound, "booking_not_found", "BookingNotFound");

        var options = await moves.GetTargetsAsync(scope, id, ct);
        return options is null
            ? this.ApiProblem(StatusCodes.Status404NotFound, "booking_not_found", "BookingNotFound")
            : Ok(BookingMoveOptionsDto.From(options));
    }

    // The unit the stay goes to is checked like the one it leaves: a unit of another org, or out of the caller's reach, is a 404.
    [HttpPost("move")]
    [ProducesResponseType(typeof(BookingMovedDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Move(Guid id, [FromBody] BookingMoveRequest request, CancellationToken ct)
    {
        var check = await this.BookingAsync(resources, authorization, id, BookingOperations.Write, ct);
        if (check.Denied is not null) return check.Denied;
        var targetId = request.PropertyId!.Value;
        var target = await this.PropertyAsync(resources, authorization, targetId, BookingOperations.Write, ct);
        if (target.Denied is not null || target.Resource!.OrgId != check.Resource!.OrgId)
            return this.ApiProblem(StatusCodes.Status404NotFound, "property_not_found", "PropertyNotFound");

        var moved = await moves.MoveAsync(check.Resource.OrgId, id, targetId, ct);
        logger.LogInformation("Booking {BookingId} moved to property {PropertyId} by user {UserId}", id, targetId, User.GetUserId());
        return Ok(BookingMovedDto.From(moved));
    }
}
