using Casazen.Core.Authorization;
using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Bookings.Controllers;

[ApiController]
[Route("api/bookings/{bookingId:guid}/special-requests")]
[Authorize(Policy = CasazenPolicies.BookingWrite)]
public sealed class BookingSpecialRequestsController(
    IBookingSpecialRequestService specialRequests,
    IHostResourceLookup hostResources,
    IAuthorizationService authorizationService,
    ILogger<BookingSpecialRequestsController> logger) : ControllerBase
{
    [HttpPost("handled")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> MarkHandled(Guid bookingId, CancellationToken cancellationToken)
    {
        var resource = await hostResources.ForBookingAsync(bookingId, cancellationToken);
        if (resource is null || !await authorizationService.IsAuthorizedAsync(User, resource, BookingOperations.Write))
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "BookingNotFound");
        if (User.GetUserId() is not { Length: > 0 } userId)
            return Unauthorized();

        var closed = await specialRequests.MarkHandledAsync(resource.OrgId, bookingId, userId, cancellationToken);
        logger.LogInformation("Special requests of booking {BookingId} marked as handled by {UserId} (closed: {Closed})", bookingId, userId, closed);
        return NoContent();
    }
}
