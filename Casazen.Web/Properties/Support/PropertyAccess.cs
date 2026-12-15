using System.Security.Claims;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Properties.Support;

public sealed class PropertyAccess(
    IPropertyService properties,
    IAuthorizationService hostAuthorization,
    IAdminAccessAuditService adminAccessAuditService,
    ILogger<PropertyAccess> logger)
{
    public async Task<(Property? Property, ActionResult? Denied)> CheckAsync(
        ClaimsPrincipal user,
        Guid id,
        HostOperationRequirement operation,
        string? auditAction = null)
    {
        var userId = user.GetUserId();
        if (string.IsNullOrEmpty(userId))
            return (null, new UnauthorizedResult());

        var property = await properties.GetPropertyRecordAsync(id);
        if (property is null)
            return (null, new NotFoundResult());

        if (!await hostAuthorization.IsAuthorizedAsync(user, HostResource.ForProperty(property), operation))
        {
            logger.LogWarning(
                "User {UserId} denied {Permission} on property {PropertyId}",
                userId, operation.PermissionKey, id);
            return (null, new ForbidResult());
        }

        if (auditAction is not null && userId != property.OwnerId && IsOrgWide(user))
            await adminAccessAuditService.LogPrivilegedPropertyAccessAsync(userId, id, property.OwnerId, auditAction);

        return (property, null);
    }

    private static bool IsOrgWide(ClaimsPrincipal user)
    {
        var roles = Auth0RolesClaimParser.Parse(user.FindAll(Casazen.Web.Authorization.ClaimsPrincipalExtensions.Auth0RolesClaim).Select(c => c.Value));
        if (roles.Count == 0)
            roles = [.. user.FindAll(ClaimTypes.Role).Select(c => c.Value)];

        return roles.Any(HostRoles.OrgWide.Contains);
    }
}
