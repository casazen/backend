using Casazen.Core.Authorization;
using Casazen.Core.Services;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Authorization.Support;

public sealed record HostResourceCheck(HostResource? Resource, ActionResult? Denied);

public static class HostResourceGuard
{
    // Another org's resource answers 404 like a missing one, so its existence never leaks; a resource of the caller's org without the permission is 403.
    public static async Task<HostResourceCheck> PropertyAsync(
        this ControllerBase controller, IHostResourceLookup lookup, IAuthorizationService authorization,
        Guid propertyId, HostOperationRequirement operation, CancellationToken ct)
    {
        var resource = await lookup.ForPropertyAsync(propertyId, ct);
        return await CheckAsync(controller, authorization, resource, operation, "property_not_found", "PropertyNotFound");
    }

    public static async Task<HostResourceCheck> BookingAsync(
        this ControllerBase controller, IHostResourceLookup lookup, IAuthorizationService authorization,
        Guid bookingId, HostOperationRequirement operation, CancellationToken ct)
    {
        var resource = await lookup.ForBookingAsync(bookingId, ct);
        return await CheckAsync(controller, authorization, resource, operation, "booking_not_found", "BookingNotFound");
    }

    public static async Task<HostScope?> HostScopeAsync(
        this ControllerBase controller, IOrgContextResolver orgs, IHostScopeResolver scopes, CancellationToken ct) =>
        await orgs.GetOrProvisionOrgIdAsync(ct) is { } orgId ? await scopes.ResolveHostScopeAsync(controller.User, orgId, ct) : null;

    private static async Task<HostResourceCheck> CheckAsync(
        ControllerBase controller, IAuthorizationService authorization, HostResource? resource,
        HostOperationRequirement operation, string notFoundCode, string notFoundKey)
    {
        if (resource is null)
            return new(null, controller.ApiProblem(StatusCodes.Status404NotFound, notFoundCode, notFoundKey));
        if (!await authorization.IsAuthorizedAsync(controller.User, resource, operation))
            return new(resource, controller.Forbid());
        return new(resource, null);
    }
}
