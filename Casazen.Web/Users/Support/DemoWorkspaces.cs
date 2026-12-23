using System.Security.Claims;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Infrastructure.Data;
using Casazen.Web.Hubs;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Infrastructure;

public static class DemoWorkspaces
{
    private const string DemoPrefix = "demo:";
    private const string WorkspacePrefix = "workspace:";

    private static bool IsLocal(string sub) =>
        sub.StartsWith(DemoPrefix, StringComparison.Ordinal) || sub.StartsWith(WorkspacePrefix, StringComparison.Ordinal);

    // The picker uses the same HTTP contract in all environments. Production must never accept a demo link.
    private static string LocalPrefix(IServiceProvider services) =>
        services.GetService<IHostEnvironment>()?.IsProduction() == true ? WorkspacePrefix : DemoPrefix;

    public sealed record Choice(Guid Id, string Name, bool Primary);

    // Only an operator can provision a local owner profile. Bind both the exact verified
    // Auth0 subject and the current org, never a mutable email or a client-supplied user id.
    public static Task<List<Choice>> ListAsync(IServiceProvider services, string sub, CancellationToken ct) =>
        ListAsync(services.GetRequiredService<AppDbContext>(), sub, LocalPrefix(services), ct);

    private static async Task<List<Choice>> ListAsync(AppDbContext db, string sub, string localPrefix, CancellationToken ct)
    {
        if (IsLocal(sub)) return [];
        var prefix = $"{localPrefix}{sub}:";
        var owners = from u in db.Users.AsNoTracking()
                     join m in db.OrgMembers.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]) on u.Id equals m.UserId
                     join o in db.Orgs on m.OrgId equals o.Id
                     where u.IsActive && o.IsActive && o.OrgType == OrgType.Host && u.OrgId == m.OrgId &&
                           m.Status == OrgMemberStatus.Active && m.Role == OrgRole.Owner &&
                           (u.Id == sub || (u.Id.StartsWith(prefix) && u.Role == UserRole.PropertyOwner &&
                             u.SupplierOrgId == null && u.Id == prefix + o.Id.ToString()))
                     select new Choice(o.Id, o.Name, u.Id == sub);
        var choices = await owners.ToListAsync(ct);
        return choices.Any(c => c.Primary) ? choices.OrderByDescending(c => c.Primary).ThenBy(c => c.Name).ToList() : [];
    }

    public static async Task<ClaimsPrincipal?> ResolveAsync(HttpContext http, ClaimsPrincipal principal)
    {
        var sub = principal.FindFirstValue("sub") ?? principal.FindFirstValue(ClaimTypes.NameIdentifier);
        // Only this resolver may issue a local identity, even when the selector is absent.
        if (sub is not null && IsLocal(sub)) return null;

        var request = http.Request;
        var selected = request.Headers["X-Demo-Workspace"];
        if (request.Path.StartsWithSegments(NotificationsHub.Path) && request.Query.TryGetValue("demoWorkspace", out var query))
        {
            if (selected.Count != 0) return null;
            selected = query;
        }
        if (selected.Count == 0) return principal;
        if (selected.Count != 1 || string.IsNullOrWhiteSpace(sub) || !Guid.TryParseExact(selected[0], "D", out var id) ||
            !await CanSelectAsync(http.RequestServices, sub, id, http.RequestAborted))
            return null;

        // Do not carry over provider roles, staff permissions, email or supplier claims.
        var profile = $"{LocalPrefix(http.RequestServices)}{sub}:{id:D}";
        return new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("sub", profile), new Claim(ClaimTypes.NameIdentifier, profile),
            new Claim(ClaimTypes.Role, nameof(UserRole.PropertyOwner))
        ], "Bearer"));
    }

    // The hub only authenticates at connect time. Recheck both owners before delivering to an existing group.
    internal static async Task<bool> CanPublishAsync(IServiceScopeFactory scopes, string userId, CancellationToken ct)
    {
        if (!IsLocal(userId)) return true;
        await using var scope = scopes.CreateAsyncScope();
        var prefix = LocalPrefix(scope.ServiceProvider);
        if (!userId.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var separator = userId.LastIndexOf(':');
        if (separator <= prefix.Length || !Guid.TryParseExact(userId[(separator + 1)..], "D", out var id))
            return false;

        return await CanSelectAsync(scope.ServiceProvider, userId[prefix.Length..separator], id, ct);
    }

    private static async Task<bool> CanSelectAsync(IServiceProvider services, string sub, Guid id, CancellationToken ct)
    {
        if (!services.GetRequiredService<IFeatureFlags>().IsEnabled(FeatureFlags.DemoWorkspaces)) return false;
        var choices = await ListAsync(services, sub, ct);
        return choices.Any(c => !c.Primary && c.Id == id);
    }
}
