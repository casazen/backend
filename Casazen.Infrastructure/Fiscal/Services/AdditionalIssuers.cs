using Casazen.Core.Entities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public static class AdditionalIssuers
{
    public enum Use
    {
        PaymentSlip,
        OwnerInvoice,
    }

    public static async Task<OrgFiscalIssuerProfile?> OfOwnerAsync(AppDbContext db, Guid orgId, Guid ownerId, Use use, CancellationToken ct)
    {
        var chosen = await db.PropertyOwners.AsNoTracking()
            .Where(o => o.Id == ownerId && o.OrgId == orgId)
            .Select(o => use == Use.PaymentSlip ? o.SlipIssuerProfileId : o.InvoiceIssuerProfileId)
            .FirstOrDefaultAsync(ct);
        if (chosen is not { } profileId)
            return null;

        return await db.OrgFiscalIssuerProfiles.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == profileId && p.OrgId == orgId && p.IsAdditionalEntity, ct);
    }
}
