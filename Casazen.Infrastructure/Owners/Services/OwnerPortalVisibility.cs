using Casazen.Core.Features;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Entities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Owners.Services;

// The caller of the portal has no org, so the reads ignore the tenant filter of the request and name the agencies explicitly.
internal static class OwnerPortalVisibility
{
    public static async Task<IReadOnlyDictionary<Guid, OwnerPortalSettings>> OfAsync(
        AppDbContext db, IFeatureFlags? flags, IEnumerable<Guid> orgIds, CancellationToken ct)
    {
        var ids = orgIds.Distinct().ToList();
        if (ids.Count == 0 || flags?.IsEnabled(FeatureFlags.OwnerPortalVisibility) != true)
            return new Dictionary<Guid, OwnerPortalSettings>();

        var rows = await db.OrgOwnerPortalSettings
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(s => ids.Contains(s.OrgId))
            .ToListAsync(ct);
        return rows.ToDictionary(s => s.OrgId, View);
    }

    public static async Task<OwnerPortalSettings> OfAsync(AppDbContext db, IFeatureFlags? flags, Guid orgId, CancellationToken ct) =>
        (await OfAsync(db, flags, [orgId], ct)).GetValueOrDefault(orgId) ?? OwnerPortalSettings.Default;

    public static OwnerPortalSettings View(OrgOwnerPortalSettings row) =>
        new(row.ShowBookings, row.ShowStatements, row.ShowDocuments, row.AllowMessages, row.DefaultLanguage, row.UpdatedAt, row.UpdatedByUserId);
}
