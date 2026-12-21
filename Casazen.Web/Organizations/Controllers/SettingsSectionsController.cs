using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Organizations.Contracts;
using Casazen.Core.Organizations.Services;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Casazen.Web.Organizations.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Organizations.Controllers;

[ApiController]
[Route("api/settings/sections")]
[Authorize]
[FeatureGate(FeatureFlags.UnifiedNavigation)]
[PrivateAnswer]
public sealed class SettingsSectionsController(
    IOrgContextResolver orgs,
    IHostScopeResolver scopes,
    IContextAuthorizationService contexts,
    IAuthorizationService authorization,
    ISettingsSectionService sections) : ControllerBase
{
    public const string SettingsAdminOnly = "settings_admin_only";

    [HttpGet]
    [ProducesResponseType(typeof(SettingsSectionsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (User.GetUserId() is not { } userId || await orgs.GetOrProvisionOrgIdAsync(ct) is not { } orgId)
            return this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden");

        var grants = (await contexts.GetUserContextsAsync(userId, ct))
            .SelectMany(c => c.Permissions.Select(p => SettingsCaller.Grant(c.ContextKey, p)))
            .ToHashSet(StringComparer.Ordinal);
        var billingAdmin = (await authorization.AuthorizeAsync(User, CasazenPolicies.OrgBillingAdmin)).Succeeded;
        var caller = new SettingsCaller(grants, billingAdmin);
        if (!caller.IsAgencyAdmin)
            return this.ApiProblem(StatusCodes.Status403Forbidden, SettingsAdminOnly, "SettingsAdminOnly");

        var scope = await scopes.ResolveHostScopeAsync(User, orgId, ct);
        var view = await sections.ListAsync(scope, orgId, caller, ct);
        return Ok(SettingsSectionsDto.From(view));
    }
}
