using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[PrivateAnswer]
[FeatureGate(FeatureFlags.ComplianceWorkbench)]
[Route("api/compliance/properties")]
[Authorize(Policy = CasazenPolicies.BookingRead)]
public sealed class PropertyObligationsController(
    IPropertyObligationsService obligations,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<PropertyObligations>>> Get(CancellationToken ct)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(ct);
        if (orgId is null || await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, ct) is not { } scope)
            return Unauthorized();

        return Ok(await obligations.GetAsync(scope, ct));
    }
}
