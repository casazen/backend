using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Casazen.Infrastructure.Marketplace.Services;

internal static class ShowcaseWrites
{
    internal static async Task<string> NewShowcaseCodeAsync(this AppDbContext db, Guid orgId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < ShowcaseBookingLimits.PublicCodeAttempts; attempt++)
        {
            var code = BookingCodes.New();
            var taken = await ShowcaseBookingService.HoldsOf(db, orgId).AnyAsync(h => h.PublicCode == code, cancellationToken)
                        || await db.ServiceRequests.IgnoreQueryFilters()
                            .AnyAsync(r => r.SupplierOrgId == orgId && r.PublicCode == code, cancellationToken);
            if (!taken)
                return code;
        }

        throw new InvalidOperationException("No free booking code found.");
    }

    /// <summary>
    /// Saves, turning a lost race into a 409: the unique index of a booking, inquiry or code, or a state that changed under a request. Under
    /// the supplier's calendar lock neither should happen; this is the guarantee that it is never a 500 if it does.
    /// </summary>
    internal static async Task SaveShowcaseAsync(this AppDbContext db, ILogger logger,
        Func<DomainConflictException> onDatabaseConflict, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw StateChanged();
        }
        catch (DbUpdateException ex) when (IsConflict(ex))
        {
            logger.LogInformation("A showcase write lost a race on the database: {SqlState}", PostgresError(ex)?.SqlState);
            throw onDatabaseConflict();
        }
    }

    private static bool IsConflict(Exception ex) =>
        PostgresError(ex)?.SqlState is PostgresErrorCodes.UniqueViolation
            or PostgresErrorCodes.SerializationFailure
            or PostgresErrorCodes.DeadlockDetected;

    private static PostgresException? PostgresError(Exception? ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
                return postgres;
        }

        return null;
    }

    internal static Task<IDbContextTransaction?> LockSupplierCalendarAsync(this AppDbContext db, Guid orgId, CancellationToken cancellationToken) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, cancellationToken, CalendarSyncService.AvailabilityLock(orgId));

    internal static async Task CommitAsync(IDbContextTransaction? transaction, CancellationToken cancellationToken)
    {
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
    }

    internal static DomainConflictException StateChanged() =>
        new(ServiceRequestErrorCodes.StateChanged, ServiceRequestErrorCodes.StateChangedMessageKey);
}
