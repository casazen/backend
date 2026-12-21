using Casazen.Core.Features;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Configuration;
using Casazen.Web.Infrastructure;
using Casazen.Web.Owners.DTOs;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace Casazen.Web.Owners.Controllers;

[ApiController]
[Route("api/owner-portal/bookings")]
[Authorize(Policy = CasazenPolicies.OwnerPortal)]
[FeatureGate(FeatureFlags.AgencyTier)]
[FeatureGate(FeatureFlags.OwnerBookingNet)]
[PrivateAnswer]
[EnableRateLimiting(RateLimitPolicies.OwnerPortalRead)]
public sealed class OwnerPortalBookingsController(
    IOwnerPortalAccessResolver accessResolver,
    IOwnerPortalBookingService bookings,
    IStringLocalizer<SharedResources> t,
    IFeatureFlags flags,
    IOptions<Auth0Options> auth0Options) : ControllerBase
{
    private readonly string? _customClaimNamespace = auth0Options.Value.CustomClaimNamespace;

    [HttpGet]
    [ProducesResponseType(typeof(OwnerPortalBookingPage), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> List(
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        [FromQuery] OwnerPortalCountBy? countBy,
        [FromQuery] Guid? propertyId,
        CancellationToken ct)
    {
        if (await AccessAsync(ct) is not { } access)
            return Unauthorized();
        return Ok(await bookings.ListAsync(
            access, from, to, countBy ?? OwnerPortalCountBy.Departure, propertyId, flags.IsEnabled(FeatureFlags.OwnerPortalLayout), ct));
    }

    [HttpGet("{bookingRef}/net")]
    [ProducesResponseType(typeof(OwnerPortalBookingNetDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Net(string bookingRef, CancellationToken ct)
    {
        if (await AccessAsync(ct) is not { } access)
            return Unauthorized();
        var share = await bookings.GetNetAsync(access, bookingRef, ct);
        var withholding = flags.IsEnabled(FeatureFlags.OwnerPortalLayout) ? await bookings.GetWithholdingAsync(access, bookingRef, ct) : null;
        return Ok(OwnerPortalBookingNetDto.From(share, kind => t[$"OwnerNetLine{kind}"].Value, withholding));
    }

    private async Task<OwnerPortalAccess?> AccessAsync(CancellationToken ct) =>
        User.GetOwnerUserId(_customClaimNamespace) is { } ownerUserId
            ? await accessResolver.ResolveAsync(ownerUserId, ct)
            : null;
}
