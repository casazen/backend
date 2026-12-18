using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.ServiceRequests.Support;

internal static class HostServiceRequestAccess
{
    // A request for no house is an org-level row: only a scope that reaches the whole org may act on it, checked here as well as by the
    // lookup (InScope) so a row handed over by another path stays refused. A bound request whose property is not loaded is not authorized
    // (fail closed).
    public static HostResource? ResourceOf(ServiceRequest request, HostScope scope) =>
        request.PropertyId is null
            ? scope.IsOrgWide && scope.OrgId == request.OrgId ? HostResource.ForOrg(request.OrgId) : null
            : request.Property is { } property ? new HostResource(request.OrgId, property.OwnerId, request.PropertyId) : null;

    // Without a property the permission is asked on the whole org, and a member limited to some properties never has it: such a request
    // would be outside its reach as soon as it was saved. While the flag is off a property is required, as before.
    public static async Task<ActionResult?> AuthorizeWithoutPropertyAsync(
        ControllerBase controller,
        IFeatureFlags features,
        IHostScopeResolver hostScopeResolver,
        IAuthorizationService authorizationService,
        Guid orgId,
        HostOperationRequirement operation,
        CancellationToken cancellationToken)
    {
        if (!features.IsEnabled(FeatureFlags.ServiceRequestWithoutProperty))
            return controller.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "ServiceRequestPropertyRequired");

        if (await hostScopeResolver.ResolveHostScopeAsync(controller.User, orgId, cancellationToken) is not { IsOrgWide: true })
            return controller.Forbid();

        return await authorizationService.IsAuthorizedAsync(controller.User, HostResource.ForOrg(orgId), operation)
            ? null
            : controller.Forbid();
    }
}
