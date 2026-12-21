using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Payments.Controllers;

[ApiController]
[Route("api/payments/tourist-tax")]
[FeatureGate(FeatureFlags.TouristTaxOnlinePayment)]
[Authorize(Policy = CasazenPolicies.PaymentRead)]
[Authorize(Policy = CasazenPolicies.BookingRead)]
public sealed class TouristTaxReceivablesController(
    ITouristTaxReceivables tax, IOrgContextResolver orgs, IHostScopeResolver scopes) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<TouristTaxReceivablePage>> List(CancellationToken ct, [FromQuery] int offset = 0)
    {
        if (offset < 0 || offset > int.MaxValue - 26)
            return BadRequest();
        var org = await orgs.GetOrProvisionOrgIdAsync(ct);
        if (org is null || await scopes.ResolveHostScopeAsync(User, org.Value, ct) is not { } scope)
            return Unauthorized();
        return Ok(await tax.ListAsync(scope, offset, ct));
    }
}
