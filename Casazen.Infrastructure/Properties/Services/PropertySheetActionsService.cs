using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.GuestPortal;
using Casazen.Core.Leases;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Properties.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Properties.Services;

public sealed class PropertySheetActionsService(
    AppDbContext db,
    ILogger<PropertySheetActionsService> logger,
    TimeProvider? timeProvider = null) : IPropertySheetActionsService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<Property> ArchiveAsync(Guid propertyId, CancellationToken cancellationToken = default)
    {
        // The property's booking lock makes the "no stay to come" check and the archive atomic with a booking created at the same time.
        var isPostgres = string.Equals(db.Database.ProviderName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.Ordinal);
        await using var transaction = isPostgres && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await BookingRepository.LockPropertyDatesAsync(db, propertyId, cancellationToken);

        var property = await RequireAsync(propertyId, cancellationToken);
        if (property.ArchivedAt is not null)
            return property;

        var todayStart = RomeCalendar.StartOfDayUtc(_clock.TodayInRome());
        var hasUpcomingStay = await db.Bookings.AnyAsync(
            b => b.PropertyId == propertyId
                && (b.Status == BookingStatus.Pending || b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn)
                && b.CheckOutDate >= todayStart,
            cancellationToken);
        if (hasUpcomingStay)
        {
            logger.LogWarning("Archive of property {PropertyId} refused: it has a stay that has not checked out yet", propertyId);
            throw new DomainConflictException(PropertyArchiveErrorCodes.HasUpcomingBookings, "PropertyArchiveHasUpcomingBookings");
        }

        if (await db.LeaseContracts.AnyAsync(LeaseOccupancy.RunsOnOrAfter(propertyId, todayStart), cancellationToken))
        {
            logger.LogWarning("Archive of property {PropertyId} refused: it has a lease that has not ended yet", propertyId);
            throw new DomainConflictException(PropertyArchiveErrorCodes.HasActiveLeases, "PropertyArchiveHasActiveLeases");
        }

        var now = _clock.GetUtcNow().UtcDateTime;
        property.ArchivedAt = now;
        property.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        logger.LogInformation("Property {PropertyId} archived", propertyId);
        return property;
    }

    public async Task<Property> UnarchiveAsync(Guid propertyId, CancellationToken cancellationToken = default)
    {
        var property = await RequireAsync(propertyId, cancellationToken);
        if (property.ArchivedAt is null)
            return property;

        property.ArchivedAt = null;
        property.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Property {PropertyId} unarchived", propertyId);
        return property;
    }

    public async Task<GuestHostExtra?> FindLateArrivalSupplementAsync(Property property, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(property);
        if (property.LateArrivalExtraId is not { } extraId)
            return null;

        return await SupplementsOf(property).FirstOrDefaultAsync(x => x.Id == extraId, cancellationToken);
    }

    public async Task<TimeOnly?> FindAgencyLateArrivalAsync(Property property, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(property);
        return await db.Orgs.AsNoTracking()
            .Where(o => o.Id == property.OrgId)
            .Select(o => o.DefaultLateArrivalUntil)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Property>> ListForExportAsync(HostScope scope, Guid? propertyId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return await db.Properties.AsNoTracking()
            .Where(p => p.OrgId == scope.OrgId)
            .InScope(scope)
            .Where(p => propertyId == null || p.Id == propertyId)
            .Include(p => p.PropertyGroup)
            .OrderBy(p => p.Name)
            .ThenBy(p => p.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task EnsureLateArrivalSupplementAsync(Property property, Guid extraId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(property);
        if (!await SupplementsOf(property).AnyAsync(x => x.Id == extraId, cancellationToken))
        {
            throw new DomainRuleException(
                PropertyGeneralDetails.LateArrivalSupplementInvalidCode, "PropertyLateArrivalSupplementInvalid");
        }
    }

    // A supplement of the property's own org that the org offers on this property: never another org's, never one the guests of this house cannot buy.
    private IQueryable<GuestHostExtra> SupplementsOf(Property property) =>
        db.GuestHostExtras.AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.OrgId == property.OrgId && x.PropertyIds.Contains(property.Id));

    private async Task<Property> RequireAsync(Guid propertyId, CancellationToken cancellationToken) =>
        await db.Properties.FirstOrDefaultAsync(p => p.Id == propertyId, cancellationToken)
            ?? throw new NotFoundException($"Property {propertyId} not found");
}
