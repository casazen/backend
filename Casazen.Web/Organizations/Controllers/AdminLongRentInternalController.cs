using Casazen.Core.Features;
using Casazen.Core.Organizations.Contracts;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Casazen.Web.Organizations.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Organizations.Controllers;

[ApiController]
[Route("api/admin/orgs/{orgId:guid}/long-rent-internal")]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
[FeatureGate(FeatureFlags.LongRentInternal)]
public sealed class AdminLongRentInternalController(
    ILongRentInternalService longRent,
    ILogger<AdminLongRentInternalController> logger) : ControllerBase
{
    [HttpPut]
    [ProducesResponseType(typeof(LongRentInternalResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Put(Guid orgId, [FromBody] LongRentInternalRequest request, CancellationToken ct)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        if (await longRent.SetAsync(orgId, request.Enabled!.Value, ct) is not { } enabled)
            return this.ApiProblem(StatusCodes.Status404NotFound, "org_not_found", "OrgNotFound");

        logger.LogInformation("Long-term rentals for internal use set to {Enabled} on org {OrgId} by staff {UserId}", enabled, orgId, User.GetUserId());
        return Ok(new LongRentInternalResponse(orgId, enabled));
    }
}
