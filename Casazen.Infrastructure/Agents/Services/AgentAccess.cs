using Casazen.Core.Agents.Contracts;
using Casazen.Core.Authorization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentAccess(
    AppDbContext db,
    IUserAuthorizationSnapshotStore snapshots,
    ILegalDocumentService legalDocuments,
    IFeatureFlags featureFlags,
    ILogger<ContextAuthorizationService> logger) : IAgentAccess, IAgentReachReader
{
    private static readonly IReadOnlySet<string> NoTokenRoles = new HashSet<string>();

    // The request in progress may be of somebody else, who tries or answers for the flow of another person: its roles are not the ones of the owner.
    private readonly ContextAuthorizationService _authorization = new(snapshots, legalDocuments, new NoRequest(), logger, featureFlags);

    public async Task<bool> CanAsync(Guid orgId, string userId, string permission, Guid? propertyId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);

        if (await ReachAsync(orgId, userId, ct) is not { } reach || (propertyId is not null && !reach.Reaches(propertyId)))
            return false;

        if (permission.StartsWith("agency.", StringComparison.Ordinal))
        {
            var member = (await snapshots.GetAsync(userId, ct)).OrgMember;
            return member is not null && OrgRoleCatalog.AgencyPermissionsOf(member.Role).Contains(permission);
        }

        foreach (var (context, key) in ContextsOf(permission))
        {
            if (await _authorization.HasPermissionOrThrowAsync(userId, context, key, ct))
                return true;
        }

        return false;
    }

    public async Task<AgentReach?> ReachAsync(Guid orgId, string userId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return null;

        var snapshot = await snapshots.GetAsync(userId, ct);
        if (snapshot is { Exists: false } or { IsActive: false } || (snapshot.OrgMember is null && snapshot.OrgId != orgId))
            return null;

        if (HostScopeResolver.Decide(snapshot, userId, NoTokenRoles, orgId) is not { } scope)
            return null;

        var administrator = snapshot.OrgMember is { } member
            ? member.Role is OrgRole.Owner or OrgRole.Admin
            : !await db.OrgMembers.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AnyAsync(m => m.OrgId == orgId, ct);
        if (scope.IsOrgWide)
            return new AgentReach(scope, null, administrator);

        var properties = await db.Properties
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(p => p.OrgId == orgId)
            .InScope(scope)
            .Select(p => p.Id)
            .ToListAsync(ct);
        return new AgentReach(scope, properties.ToHashSet(), administrator);
    }

    // «long-rent:property.read» names the area; without it the area is the one the permission belongs to.
    internal static IEnumerable<(string Context, string Permission)> ContextsOf(string permission)
    {
        if (permission.IndexOf(':', StringComparison.Ordinal) is > 0 and var colon)
            return [(permission[..colon], permission[(colon + 1)..])];
        if (permission.StartsWith("agents.", StringComparison.Ordinal))
            return OrgRoleCatalog.RentalContexts.Select(context => (context, permission));
        if (permission.StartsWith("org.", StringComparison.Ordinal))
            return [(AccountContext.Key, permission)];
        return permission.StartsWith("lease.", StringComparison.Ordinal) || permission.StartsWith("rent.", StringComparison.Ordinal)
            ? [(OrgRoleCatalog.LongRent, permission)]
            : [(OrgRoleCatalog.ShortRent, permission)];
    }

    private sealed class NoRequest : IHttpContextAccessor
    {
        public HttpContext? HttpContext
        {
            get => null;
            set => throw new NotSupportedException();
        }
    }
}
