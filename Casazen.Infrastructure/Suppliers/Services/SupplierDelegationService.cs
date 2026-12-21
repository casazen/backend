using Casazen.Core.Features;
using Casazen.Core.Suppliers.Contracts;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Suppliers.Services;

public sealed class SupplierDelegationService(AppDbContext db, IFeatureFlags featureFlags) : ISupplierDelegationService
{
    public async Task<SupplierDelegationGrant?> FindGrantAsync(
        Guid agencyOrgId, Guid supplierOrgId, string actorUserId, CancellationToken cancellationToken = default)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.SupplierDelegatedAccess) || string.IsNullOrWhiteSpace(actorUserId))
            return null;

        var granted = await db.TrustedSuppliers
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AnyAsync(ts => ts.OrgId == agencyOrgId && ts.SupplierOrgId == supplierOrgId && ts.DelegatedAccessEnabled,
                cancellationToken);

        return granted ? new SupplierDelegationGrant(agencyOrgId, supplierOrgId, actorUserId) : null;
    }

    public async Task<IReadOnlySet<Guid>> AgencyRequestIdsAsync(
        SupplierDelegationGrant grant, IReadOnlyCollection<Guid> requestIds, CancellationToken cancellationToken = default)
    {
        if (requestIds.Count == 0)
            return new HashSet<Guid>();

        var ids = requestIds.Distinct().ToList();
        var owned = await db.ServiceRequests
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(r => ids.Contains(r.Id) && r.OrgId == grant.AgencyOrgId && r.SupplierOrgId == grant.SupplierOrgId)
            .Select(r => r.Id)
            .ToListAsync(cancellationToken);
        return owned.ToHashSet();
    }
}
