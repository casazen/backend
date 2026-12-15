using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed class SupplierSiteService(AppDbContext db)
{
    // Restrict public reads to entitlement and site settings, including the bulk sitemap query.
    public static IQueryable<Org> SiteOrgs(AppDbContext db) =>
        db.Orgs.AsNoTracking().Where(o => o.OrgType == OrgType.Supplier)
            .Select(o => new Org
            {
                Id = o.Id,
                OrgType = o.OrgType,
                IsActive = o.IsActive,
                SubscriptionStatus = o.SubscriptionStatus,
                CommercialPaymentConfirmed = o.CommercialPaymentConfirmed,
                CommercialPaidAddonsJson = o.CommercialPaidAddonsJson,
                SupplierSiteDomainsJson = o.SupplierSiteDomainsJson,
            });

    public async Task<SupplierSiteSettings?> GetAsync(Guid orgId, CancellationToken ct)
    {
        var org = await SiteOrgs(db).SingleOrDefaultAsync(o => o.Id == orgId, ct);
        return org is null ? null : SupplierSiteSettings.From(org);
    }

    public async Task<SupplierSiteSettings?> SaveAsync(Guid orgId, SupplierSite site, CancellationToken ct)
    {
        var org = await db.Orgs.SingleOrDefaultAsync(o => o.Id == orgId && o.OrgType == OrgType.Supplier, ct);
        if (org is null || !SupplierPlans.For(org).Smart) return null;
        org.SupplierSiteDomainsJson = JsonSerializer.Serialize(site);
        await db.SaveChangesAsync(ct);
        return SupplierSiteSettings.From(org);
    }
}
