using Casazen.Core.Features;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Users.Contracts;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Casazen.Web.Properties.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Properties.Controllers;

[ApiController]
[Route("api/orgs/me/property-defaults")]
[Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
[FeatureGate(FeatureFlags.PropertyStartingValues)]
[PrivateAnswer]
public sealed class PropertyStartingValuesController(
    IOrgContextResolver orgs,
    IPropertyStartingValuesService startingValues,
    IUserReferenceLookup users) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(PropertyStartingValuesDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Get(CancellationToken ct) => AnswerAsync(orgId => startingValues.GetAsync(orgId, ct), ct);

    [HttpPut("values")]
    [ProducesResponseType(typeof(PropertyStartingValuesDto), StatusCodes.Status200OK)]
    public Task<IActionResult> PutValues([FromBody] PropertyStartingSheetRequest request, CancellationToken ct) =>
        AnswerAsync(orgId => startingValues.SaveSheetAsync(orgId, request.ToSheet(), User.GetUserId(), ct), ct);

    [HttpPut("pricing")]
    [ProducesResponseType(typeof(PropertyStartingValuesDto), StatusCodes.Status200OK)]
    public Task<IActionResult> PutPricing([FromBody] PropertyStartingPricingRequest request, CancellationToken ct) =>
        AnswerAsync(orgId => startingValues.SavePricingAsync(orgId, request.ToPricing(), User.GetUserId(), ct), ct);

    private async Task<IActionResult> AnswerAsync(Func<Guid, Task<PropertyStartingValues>> read, CancellationToken ct)
    {
        if (await orgs.GetOrProvisionOrgIdAsync(ct) is not { } orgId)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");
        var values = await read(orgId);
        return Ok(PropertyStartingValuesDto.From(values, await users.FindAsync(values.UpdatedByUserId, ct)));
    }
}
