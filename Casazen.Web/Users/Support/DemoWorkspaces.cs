using System.Security.Claims;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Infrastructure;

public static class DemoWorkspaces
{
    public sealed record Choice(Guid Id, string Name, bool Primary);

    // Only an operator can provision a local demo profile. Bind both the exact verified
    // Auth0 subject and the current org, never a mutable email or a client-supplied user id.
    public static async Task<List<Choice>> ListAsync(AppDbContext db, string sub, CancellationToken ct)
    {
        if (sub.StartsWith("demo:", StringComparison.Ordinal)) return [];
        var prefix = $"demo:{sub}:";
        var owners = from u in db.Users.AsNoTracking()
                     join m in db.OrgMembers.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]) on u.Id equals m.UserId
                     join o in db.Orgs on m.OrgId equals o.Id
                     where u.IsActive && o.IsActive && u.OrgId == m.OrgId &&
                           m.Status == OrgMemberStatus.Active && m.Role == OrgRole.Owner &&
                           (u.Id == sub || (u.Id.StartsWith(prefix) && u.Role == UserRole.PropertyOwner &&
                             u.SupplierOrgId == null && u.Id == prefix + o.Id.ToString()))
                     select new Choice(o.Id, o.Name, u.Id == sub);
        var choices = await owners.ToListAsync(ct);
        return choices.Any(c => c.Primary) ? choices.OrderByDescending(c => c.Primary).ThenBy(c => c.Name).ToList() : [];
    }

    public static async Task<ClaimsPrincipal?> ResolveAsync(HttpContext http, ClaimsPrincipal principal)
    {
        var request = http.Request;
        var selected = request.Headers["X-Demo-Workspace"];
        if (request.Path.StartsWithSegments("/hubs/notifications") && request.Query.ContainsKey("demoWorkspace"))
            selected = request.Query["demoWorkspace"];
        if (selected.Count == 0) return principal;
        var sub = principal.FindFirstValue("sub") ?? principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(sub) || !Guid.TryParseExact(selected.ToString(), "D", out var id) ||
            !http.RequestServices.GetRequiredService<IFeatureFlags>().IsEnabled(FeatureFlags.DemoWorkspaces))
            return null;

        var db = http.RequestServices.GetRequiredService<AppDbContext>();
        var choices = await ListAsync(db, sub, http.RequestAborted);
        if (!choices.Any(c => !c.Primary && c.Id == id)) return null;

        // Do not carry over provider roles, staff permissions, email or supplier claims.
        var profile = $"demo:{sub}:{id:D}";
        return new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("sub", profile), new Claim(ClaimTypes.NameIdentifier, profile),
            new Claim(ClaimTypes.Role, nameof(UserRole.PropertyOwner))
        ], "Bearer"));
    }
}
