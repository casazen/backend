using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.ServiceRequests.Services;

internal static class OrgRequestCurrency
{
    // An org has no currency of its own: a request made for no property is priced in the currency most of its short-rent houses use,
    // the euro when it has none (the rule of the Home).
    public static async Task<string> OfAsync(AppDbContext db, Guid orgId, CancellationToken cancellationToken)
    {
        var currencies = await db.Properties
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(p => p.OrgId == orgId && p.RentalMode == RentalMode.Short)
            .Select(p => p.Currency)
            .ToListAsync(cancellationToken);
        return ReportCurrencyRules.Choose(currencies, requested: null).Currency;
    }
}
