using Casazen.Core.Features;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Users.Contracts;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Casazen.Web.Owners.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Owners.Controllers;

[ApiController]
[Route("api/orgs/me/owner-portal")]
[Authorize(Policy = CasazenPolicies.AgencyOwnerManage)]
[FeatureGate(FeatureFlags.OwnerPortalVisibility)]
[PrivateAnswer]
public sealed class OwnerPortalSettingsController(
    IOrgContextResolver orgs,
    IOwnerPortalSettingsService settings,
    IUserReferenceLookup users) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(OwnerPortalSettingsDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Get(CancellationToken ct) => AnswerAsync(orgId => settings.GetAsync(orgId, ct), ct);

    [HttpPut]
    [ProducesResponseType(typeof(OwnerPortalSettingsDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Put([FromBody] OwnerPortalSettingsRequest request, CancellationToken ct) =>
        AnswerAsync(orgId => settings.SaveAsync(orgId, request.ToSettings(), User.GetUserId(), ct), ct);

    private async Task<IActionResult> AnswerAsync(Func<Guid, Task<OwnerPortalSettings>> read, CancellationToken ct)
    {
        if (await orgs.GetOrProvisionOrgIdAsync(ct) is not { } orgId)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");
        var stored = await read(orgId);
        return Ok(OwnerPortalSettingsDto.From(stored, await users.FindAsync(stored.UpdatedByUserId, ct)));
    }
}
