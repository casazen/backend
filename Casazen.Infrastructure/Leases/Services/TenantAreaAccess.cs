using Casazen.Core.Entities.Enums;
using Casazen.Core.Leases;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Leases.Services;

public static class TenantAreaAccess
{
    // The query narrows by the address in the database; the rule of the tenant area then decides, so the profile never says yes where the area says no.
    public static async Task<bool> HasAccessAsync(AppDbContext db, string? verifiedEmail, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (string.IsNullOrWhiteSpace(verifiedEmail))
            return false;

        var lowered = verifiedEmail.Trim().ToLowerInvariant();
        var parties = await db.LeaseContracts.IgnoreQueryFilters().AsNoTracking()
            .Where(LeaseTenantAreaRules.VisibleToTenant)
            .SelectMany(lease => lease.Parties)
            .Where(p => p.Role == PartyRole.Tenant && p.AnonymizedAt == null && p.ContactEmail.Trim().ToLower() == lowered)
            .ToListAsync(ct);
        return parties.Any(p => LeaseTenantAreaRules.IsTenantParty(p, verifiedEmail));
    }
}
