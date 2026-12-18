using System.Security.Claims;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Infrastructure;

/// <summary>
/// Resolves the supplier org for <c>/api/supplier/*</c> routes.
/// Unlike <see cref="IOrgContextResolver"/>, never provisions a host org. The org comes only from the caller's own
/// supplier link, never from its email (A4-23, A1-13): an existing profile is joined by invite or claim (SU-02).
/// </summary>
public interface ISupplierOrgContextResolver
{
    Task<Guid?> GetOrProvisionSupplierOrgIdAsync(CancellationToken cancellationToken = default);

    Task<Guid?> GetLinkedSupplierOrgIdAsync(CancellationToken cancellationToken = default);
}

public sealed class SupplierOrgContextResolver(
    IHttpContextAccessor httpContextAccessor,
    IUserService userService,
    ISupplierService supplierService,
    AppDbContext db,
    IAuth0ManagementService auth0Management,
    IUserAuthorizationCache authorizationCache,
    Casazen.Web.Suppliers.Support.ISupplierDelegationContext delegation) : ISupplierOrgContextResolver
{
    public async Task<Guid?> GetOrProvisionSupplierOrgIdAsync(CancellationToken cancellationToken = default)
    {
        // A delegated request works on the supplier of the grant, which only a delegable route has: never on the caller's own
        // org, and never provisions one.
        if (delegation.Requested)
            return delegation.Grant?.SupplierOrgId;

        var sub = ResolveSub();
        if (string.IsNullOrWhiteSpace(sub))
            return null;

        var (jwtEmail, firstName, lastName) = ResolveProfileClaims();
        var user = await userService.GetCurrentUserAsync(sub, jwtEmail, firstName, lastName);

        // Resolve email: JWT claim → DB record → Auth0 Management API. It only fills the contact of a profile
        // provisioned for a Supplier role without any link; it never selects an existing profile (A4-23).
        var email = ResolveEmail(jwtEmail, user);
        if (string.IsNullOrWhiteSpace(email) && user is not null)
        {
            // Last resort: fetch from Auth0 Management API. This call is cached
            // by the underlying service and only happens once per user whose JWT
            // lacks the email claim.
            var profile = await auth0Management.GetUserProfileAsync(sub);
            if (profile is not null && !string.IsNullOrWhiteSpace(profile.Email))
            {
                email = profile.Email;
                user.Email = email;
                await userService.UpdateUserAsync(user);
            }
        }

        var previousSupplierOrgId = user?.SupplierOrgId;
        var orgId = await supplierService.GetOrProvisionSupplierOrgIdAsync(
            sub, email, firstName, lastName, cancellationToken);

        // No Auth0 call here: this runs on every /api/supplier/* request. The Supplier role is
        // assigned when the account is linked (SuppliersController.Register / Claim); callers that
        // reach this resolver already hold it (RequireSupplier) or get it from the DB link.
        if (orgId is Guid linkedOrgId && previousSupplierOrgId != linkedOrgId)
        {
            authorizationCache.Invalidate(sub);
        }

        return orgId;
    }

    public async Task<Guid?> GetLinkedSupplierOrgIdAsync(CancellationToken cancellationToken = default)
    {
        if (delegation.Requested)
            return delegation.Grant?.SupplierOrgId;

        var sub = ResolveSub();
        if (string.IsNullOrWhiteSpace(sub))
            return null;

        var user = await userService.GetUserAsync(sub);
        if (user is null)
            return null;

        if (user.SupplierOrgId is Guid supplierOrgId &&
            await HasSupplierOrgWithProfileAsync(supplierOrgId, cancellationToken))
        {
            return supplierOrgId;
        }

        if (user.OrgId is Guid linkedOrgId &&
            await HasSupplierOrgWithProfileAsync(linkedOrgId, cancellationToken))
        {
            return linkedOrgId;
        }

        return null;
    }

    private async Task<bool> HasSupplierOrgWithProfileAsync(Guid orgId, CancellationToken cancellationToken)
    {
        var isSupplierOrg = await db.Orgs.AsNoTracking()
            .AnyAsync(o => o.Id == orgId && o.OrgType == OrgType.Supplier, cancellationToken);
        if (!isSupplierOrg)
            return false;

        return await db.SupplierProfiles.AsNoTracking()
            .AnyAsync(sp => sp.OrgId == orgId, cancellationToken);
    }

    private static string ResolveEmail(string jwtEmail, Core.Entities.User? user)
    {
        if (!string.IsNullOrWhiteSpace(jwtEmail))
            return jwtEmail;
        if (user is not null && !string.IsNullOrWhiteSpace(user.Email))
            return user.Email;
        return string.Empty;
    }

    private string? ResolveSub()
    {
        var user = httpContextAccessor.HttpContext?.User;
        if (user is null)
            return null;

        return user.FindFirstValue("sub")
            ?? user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? user.FindFirstValue("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier");
    }

    private (string Email, string FirstName, string LastName) ResolveProfileClaims()
    {
        var principal = httpContextAccessor.HttpContext?.User;
        if (principal is null)
            return (string.Empty, string.Empty, string.Empty);

        return AccountEmailResolver.ReadProfile(principal);
    }
}
