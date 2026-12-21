using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Owners.Contracts;
using Casazen.Web.Authorization;
using Casazen.Web.Authorization.Support;
using Casazen.Web.Infrastructure;
using Casazen.Web.Owners.DTOs;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Owners.Controllers;

[ApiController]
[Route("api/bookings/{id:guid}/owner-net")]
[Authorize(Policy = CasazenPolicies.BookingRead)]
[FeatureGate(FeatureFlags.OwnerBookingNet)]
[PrivateAnswer]
public sealed class OwnerBookingNetController(
    IHostResourceLookup resources,
    IAuthorizationService authorization,
    IOwnerBookingNetService net,
    IStringLocalizer<SharedResources> t) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(OwnerBookingNetDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var check = await this.BookingAsync(resources, authorization, id, BookingOperations.Read, ct);
        if (check.Denied is not null) return check.Denied;
        if (!await authorization.IsAuthorizedAsync(User, check.Resource!, PaymentOperations.Read)) return Forbid();

        var result = await net.GetAsync(check.Resource!.OrgId, id, ct);
        if (result is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, "booking_not_found", "BookingNotFound");
        if (!result.HasOwners)
            return NoContent();
        return Ok(OwnerBookingNetDto.From(result, kind => t[$"OwnerNetLine{kind}"].Value));
    }
}
