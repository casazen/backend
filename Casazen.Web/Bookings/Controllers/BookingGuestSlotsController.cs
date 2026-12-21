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
[Route("api/bookings/{id:guid}/guest-slots")]
[Authorize(Policy = CasazenPolicies.BookingRead)]
[FeatureGate(FeatureFlags.BookingGuestSlots)]
[PrivateAnswer]
public sealed class BookingGuestSlotsController(
    IHostResourceLookup resources,
    IAuthorizationService authorization,
    IBookingGuestSlotService slots) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(BookingGuestSlotsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var check = await this.BookingAsync(resources, authorization, id, BookingOperations.Read, ct);
        if (check.Denied is not null) return check.Denied;

        var result = await slots.GetAsync(check.Resource!.OrgId, id, ct);
        if (result is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, "booking_not_found", "BookingNotFound");

        var personalData = (await authorization.AuthorizeAsync(User, CasazenPolicies.GuestRead)).Succeeded;
        return Ok(BookingGuestSlotsDto.From(result, personalData));
    }
}
