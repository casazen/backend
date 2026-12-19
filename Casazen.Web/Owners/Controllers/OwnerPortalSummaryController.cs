using Casazen.Core.Features;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Configuration;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace Casazen.Web.Owners.Controllers;

[ApiController]
[Route("api/owner-portal/summary")]
[Authorize(Policy = CasazenPolicies.OwnerPortal)]
[FeatureGate(FeatureFlags.AgencyTier)]
[FeatureGate(FeatureFlags.OwnerBookingNet)]
[FeatureGate(FeatureFlags.OwnerPortalLayout)]
[PrivateAnswer]
[EnableRateLimiting(RateLimitPolicies.OwnerPortalRead)]
public sealed class OwnerPortalSummaryController(
    IOwnerPortalAccessResolver accessResolver,
    IOwnerPortalSummaryService summary,
    IOptions<Auth0Options> auth0Options) : ControllerBase
{
    private readonly string? _customClaimNamespace = auth0Options.Value.CustomClaimNamespace;

    [HttpGet]
    [ProducesResponseType(typeof(OwnerPortalSummary), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Get([FromQuery] int? year, [FromQuery] int? month, CancellationToken ct)
    {
        if (User.GetOwnerUserId(_customClaimNamespace) is not { } ownerUserId)
            return Unauthorized();
        var access = await accessResolver.ResolveAsync(ownerUserId, ct);
        return Ok(await summary.GetAsync(access, year, month, ct));
    }
}
