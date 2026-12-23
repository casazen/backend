using Casazen.Core.Authorization;
using Casazen.Core.TouristTax.Contracts;
using Casazen.Web.Authorization;
using Casazen.Web.Authorization.Support;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.TouristTax.Controllers;

[ApiController]
[Route("api/tourist-tax/in-use")]
[Authorize(Policy = CasazenPolicies.PropertyRead)]
[PrivateAnswer]
public sealed class TouristTaxInUseController(
    IOrgContextResolver orgs,
    IHostScopeResolver scopes,
    ITouristTaxInUseService touristTax) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(TouristTaxInUse), StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(CancellationToken ct) =>
        await this.HostScopeAsync(orgs, scopes, ct) is { } scope ? Ok(await touristTax.GetAsync(scope, ct)) : NotFound();
}
