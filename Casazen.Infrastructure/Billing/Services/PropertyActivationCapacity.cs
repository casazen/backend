using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Casazen.Infrastructure.Services;

internal static class PropertyActivationCapacity
{
    // Both changes can turn the same property into a billed unit. Read the other flag under the
    // same lock used by creation and quantity changes, and hold it through the caller's save.
    internal static async Task<IDbContextTransaction?> ReserveAsync(
        AppDbContext db, Guid orgId, Guid propertyId, bool unpausing, CancellationToken ct)
    {
        var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.OrgPropertySlot, orgId.ToString("N")));
        try
        {
            var capacity = await (
                from property in db.Properties
                join org in db.Orgs on property.OrgId equals org.Id
                where property.OrgId == orgId && property.Id == propertyId && !property.IsDeleted && !property.IsTestData
                    && org.CommercialCatalog == CommercialCatalogs.Base31
                    && (unpausing ? property.IsActive && property.IsPaused : !property.IsActive && !property.IsPaused)
                select new { org.CommercialRoomAllowance, org.CommercialPaymentConfirmed })
                .SingleOrDefaultAsync(ct);

            if (capacity is not null && (!capacity.CommercialPaymentConfirmed ||
                await CommercialUsageJob.BilledPropertiesAsync(db, orgId, ct) >= capacity.CommercialRoomAllowance))
                throw new DomainForbiddenException("plan_limit_reached", "PlanLimitReached");

            return transaction;
        }
        catch
        {
            if (transaction is not null)
                await transaction.DisposeAsync();
            throw;
        }
    }
}
