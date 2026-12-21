using Casazen.Core.Cleaning;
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
[FeatureGate(FeatureFlags.DashboardCleaningAssign)]
[Authorize(Policy = CasazenPolicies.ServiceRequestWrite)]
public class BookingCleaningController(
    IBookingCleaningAssignmentService cleanings,
    IHostResourceLookup hostResources,
    IAuthorizationService authorizationService,
    IOrgContextResolver orgContextResolver) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(BookingCleaningOptionsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BookingCleaningOptionsDto>> Get(Guid bookingId, CancellationToken cancellationToken)
    {
        var access = await AuthorizeAsync(bookingId, cancellationToken);
        if (access.Result is not null)
            return access.Result;

        Response.Headers.CacheControl = "private, no-store";
        var options = await cleanings.GetOptionsAsync(access.OrgId, bookingId, cancellationToken);
        return Ok(BookingCleaningOptionsDto.From(options));
    }

    [HttpPut]
    [ProducesResponseType(typeof(BookingCleaningAssignmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<BookingCleaningAssignmentDto>> Assign(
        Guid bookingId,
        [FromBody] AssignBookingCleaningRequest request,
        CancellationToken cancellationToken)
    {
        if (User.GetUserId() is not { Length: > 0 } userId)
            return Unauthorized();

        var access = await AuthorizeAsync(bookingId, cancellationToken);
        if (access.Result is not null)
            return access.Result;

        var assignment = await cleanings.AssignAsync(access.OrgId, bookingId, request.SupplierOrgId!.Value, userId, cancellationToken);
        return Ok(BookingCleaningAssignmentDto.From(assignment));
    }

    private sealed record Access(Guid OrgId, ActionResult? Result);

    // The booking is read through the tenant filter, so another org's answers like a missing one; the permission is the one of a service
    // request on the property of the booking, as on the interventions page.
    private async Task<Access> AuthorizeAsync(Guid bookingId, CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null)
            return new Access(Guid.Empty, Unauthorized());

        var booking = await hostResources.ForBookingAsync(bookingId, cancellationToken);
        if (booking is null || booking.OrgId != orgId.Value)
        {
            return new Access(orgId.Value, this.ApiProblem(
                StatusCodes.Status404NotFound, BookingCleaningAssignRules.BookingNotFound, BookingCleaningAssignRules.BookingNotFoundMessageKey));
        }

        return await authorizationService.IsAuthorizedAsync(User, booking, ServiceRequestOperations.Write)
            ? new Access(orgId.Value, null)
            : new Access(orgId.Value, Forbid());
    }
}
