using System.Security.Claims;
using Casazen.Core.Suppliers;
using Casazen.Core.Suppliers.Contracts;
using Casazen.Web.Authorization;
using Microsoft.AspNetCore.Authorization;

namespace Casazen.Web.Suppliers.Support;

public interface ISupplierDelegationContext
{
    bool Requested { get; }

    SupplierDelegationGrant? Grant { get; }

    Task<SupplierDelegationGrant?> AuthorizeAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default);
}

public sealed class SupplierDelegationContext(
    IHttpContextAccessor httpContextAccessor,
    Casazen.Web.Infrastructure.IOrgContextResolver orgContextResolver,
    ISupplierDelegationService delegationService,
    ILogger<SupplierDelegationContext> logger) : ISupplierDelegationContext
{
    public bool Requested =>
        httpContextAccessor.HttpContext?.Request.Headers.ContainsKey(SupplierDelegation.HeaderName) == true;

    public SupplierDelegationGrant? Grant { get; private set; }

    public async Task<SupplierDelegationGrant?> AuthorizeAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        if (Grant is not null)
            return Grant;

        var http = httpContextAccessor.HttpContext;
        var userId = user.GetUserId();
        if (http is null || string.IsNullOrWhiteSpace(userId) ||
            !SupplierDelegation.TryParseHeader(http.Request.Headers[SupplierDelegation.HeaderName], out var supplierOrgId))
            return null;

        // Resolved from the request services: the authorization service depends on every handler, this context included.
        var authorization = http.RequestServices.GetRequiredService<IAuthorizationService>();
        if (!(await authorization.AuthorizeAsync(user, CasazenPolicies.TrustedSupplierManage)).Succeeded)
            return Denied(userId, supplierOrgId, "not an admin of the trusted suppliers");

        var agencyOrgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (agencyOrgId is null)
            return Denied(userId, supplierOrgId, "no agency org");

        Grant = await delegationService.FindGrantAsync(agencyOrgId.Value, supplierOrgId, userId, cancellationToken);
        if (Grant is null)
            return Denied(userId, supplierOrgId, "no delegated access");

        // The audit trail of the work done for the supplier: who, for which agency, on which supplier, what.
        logger.LogInformation(
            "Delegated supplier access: user {UserId} of agency {AgencyOrgId} on supplier {SupplierOrgId}: {Method} {Path}",
            userId, agencyOrgId, supplierOrgId, http.Request.Method, http.Request.Path.Value);
        return Grant;
    }

    private SupplierDelegationGrant? Denied(string userId, Guid supplierOrgId, string reason)
    {
        logger.LogWarning(
            "Delegated supplier access refused to user {UserId} on supplier {SupplierOrgId}: {Reason}", userId, supplierOrgId, reason);
        return null;
    }
}
