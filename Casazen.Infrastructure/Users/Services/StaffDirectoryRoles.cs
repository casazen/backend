using System.Linq.Expressions;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;

namespace Casazen.Infrastructure.Services;

// Presentation only. Authorization remains with the platform and workspace policies.
public static class StaffDirectoryRoles
{
    private static readonly Dictionary<string, Expression<Func<User, bool>>> Rules = new()
    {
        ["SuperAdmin"] = u => u.Role == UserRole.Admin || u.ContextMemberships.Any(m => m.ContextKey == "admin" && m.Role.RoleKey == "platform_admin"),
        ["WorkspaceAdmin"] = u => u.ContextMemberships.Any(m => m.ContextKey == AccountContext.Key && m.Role.RoleKey == AccountContext.RoleKeys.Admin),
        ["Supplier"] = u => u.SupplierOrgId != null || u.Role == UserRole.Supplier || u.ContextMemberships.Any(m => m.ContextKey == "supplier"),
        ["Agency"] = u => u.Org != null && u.Org.OrgType == OrgType.Host && u.Org.IsAgency,
        ["Host"] = u => u.Org != null && u.Org.OrgType == OrgType.Host && !u.Org.IsAgency,
        ["WorkspaceOwner"] = u => u.ContextMemberships.Any(m => m.ContextKey == AccountContext.Key && m.Role.RoleKey == AccountContext.RoleKeys.Owner),
    };

    private static readonly Dictionary<string, Func<User, bool>> Checks = Rules.ToDictionary(r => r.Key, r => r.Value.Compile());

    public static Expression<Func<User, bool>>? Filter(string? role) => role is null ? null : Rules.GetValueOrDefault(role == "Admin" ? "SuperAdmin" : role);

    public static string[] For(User user) => Checks.Where(r => r.Value(user)).Select(r => r.Key).ToArray();
}
