using Casazen.Core.Suppliers;
using Casazen.Core.Suppliers.Contracts;
using Casazen.Web.Suppliers.Support;
using Microsoft.AspNetCore.Authorization;

namespace Casazen.Web.Authorization;

public sealed record SupplierAccessRequirement : IAuthorizationRequirement;

/// <summary>
/// The <c>RequireSupplier</c> policy: the caller's own <c>Supplier</c> role, or, with the <c>X-Casazen-Delegated-Supplier</c> header,
/// an agency admin working for its trusted supplier on a <see cref="SupplierDelegableAttribute"/> route. With the header the role is
/// never enough: a supplier route that is not delegable is refused, whoever calls it.
/// </summary>
public sealed class SupplierAccessAuthorizationHandler(
    IHttpContextAccessor httpContextAccessor,
    ISupplierDelegationContext delegation,
    ISupplierDelegationService delegationService) : AuthorizationHandler<SupplierAccessRequirement>
{
    public const string SupplierRole = "Supplier";

    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, SupplierAccessRequirement requirement)
    {
        if (!delegation.Requested)
        {
            if (context.User.IsInRole(SupplierRole))
                context.Succeed(requirement);
            return;
        }

        var http = httpContextAccessor.HttpContext;
        var route = http?.GetEndpoint()?.Metadata.GetMetadata<SupplierDelegableAttribute>();
        if (http is null || route is null ||
            await delegation.AuthorizeAsync(context.User, http.RequestAborted) is not { } grant ||
            (route.AgencyRequest &&
                (!Guid.TryParse(http.Request.RouteValues["id"]?.ToString(), out var id) ||
                 !(await delegationService.AgencyRequestIdsAsync(grant, [id], http.RequestAborted)).Contains(id))))
        {
            context.Fail(new AuthorizationFailureReason(this, SupplierDelegation.DeniedCode));
            return;
        }

        context.Succeed(requirement);
    }
}
