using Casazen.Core.Suppliers;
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
    ISupplierDelegationContext delegation) : AuthorizationHandler<SupplierAccessRequirement>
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
        var delegable = http?.GetEndpoint()?.Metadata.GetMetadata<SupplierDelegableAttribute>() is not null;
        if (!delegable || await delegation.AuthorizeAsync(context.User, http!.RequestAborted) is null)
        {
            context.Fail(new AuthorizationFailureReason(this, SupplierDelegation.DeniedCode));
            return;
        }

        context.Succeed(requirement);
    }
}
