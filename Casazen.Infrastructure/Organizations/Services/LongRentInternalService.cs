using Casazen.Core.Organizations.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Organizations.Services;

public sealed class LongRentInternalService(AppDbContext db, IUserAuthorizationCache authorization) : ILongRentInternalService
{
    public async Task<bool?> SetAsync(Guid orgId, bool enabled, CancellationToken ct = default)
    {
        var org = await db.Orgs.IgnoreQueryFilters().FirstOrDefaultAsync(o => o.Id == orgId, ct);
        if (org is null)
            return null;

        org.LongRentInternal = enabled;
        await db.SaveChangesAsync(ct);

        // The contexts of a user are cached: who works in the org gets the change at the next request, not at the end of the cache.
        var users = await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.OrgId == orgId).Select(u => u.Id)
            .Union(db.OrgMembers.IgnoreQueryFilters().AsNoTracking().Where(m => m.OrgId == orgId).Select(m => m.UserId))
            .ToListAsync(ct);
        foreach (var userId in users)
            authorization.Invalidate(userId);
        return enabled;
    }
}
