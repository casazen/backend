using Casazen.Core.Authorization;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.Orgs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// The overview of the org for the home of the account (AM-02c): the standing of the plan, the seats, the properties, the
/// invitations, the requests for access, the trusted suppliers, the Alloggiati credentials and the latest activity of people, in
/// one answer, so the page does not compose six requests and repeat the permissions of each. For the owner and the
/// administrators (policy <see cref="CasazenPolicies.OrgMembersManage"/>); a section whose own permission the caller lacks is
/// left out. Context <c>docs/documentazione-tecnica.md#2-workspace-identità-e-onboarding</c> part 6.
/// </summary>
[ApiController]
[Route("api/orgs/me/overview")]
[Authorize(Policy = CasazenPolicies.OrgMembersManage)]
public class OrgOverviewController(
    IOrgOverviewService overview,
    IContextAuthorizationService contextAuthorization,
    IHostScopeResolver hostScopeResolver,
    IOrgContextResolver orgContextResolver) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(OrgOverviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<OrgOverviewResponse>> Get(
        CancellationToken cancellationToken,
        [FromServices] Casazen.Core.Features.IFeatureFlags? flags = null)
    {
        var caller = await this.ResolveOrgTeamCallerAsync(orgContextResolver, cancellationToken);
        if (caller.Problem is not null)
            return caller.Problem;

        if (await hostScopeResolver.ResolveHostScopeAsync(User, caller.OrgId, cancellationToken) is not { } scope)
            return Forbid();

        var permissions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var permission in OrgOverviewSections.All)
        {
            if (await contextAuthorization.HasPermissionAsync(caller.UserId, AccountContext.Key, permission, cancellationToken))
                permissions.Add(permission);
        }

        var response = OrgOverviewResponse.From(await overview.GetAsync(caller.OrgId, scope, permissions, cancellationToken));
        if (flags?.IsEnabled(Casazen.Core.Features.FeatureFlags.OrgOverviewDetails) == true)
            response.Details = OrgOverviewDetailsDto.From(await overview.GetDetailsAsync(caller.OrgId, scope, permissions, cancellationToken));
        return Ok(response);
    }
}
