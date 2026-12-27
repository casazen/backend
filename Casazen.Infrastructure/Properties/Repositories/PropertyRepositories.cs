using Casazen.Core.Authorization;
using Casazen.Core.DTOs;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Leases;
using Casazen.Core.Repositories;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Repositories;

public class PropertyRepository(AppDbContext context, IConfiguration? configuration = null) : IPropertyRepository
{
    public async Task<Property?> GetByIdAsync(Guid id)
    {
        return await context.Properties
            .Include(p => p.Bookings)
            .Include(p => p.OtaIntegrations)
            .Include(p => p.CancellationPolicy)
            .FirstOrDefaultAsync(p => p.Id == id);
    }

    public async Task<Property?> GetRecordAsync(Guid id)
    {
        return await context.Properties.FirstOrDefaultAsync(p => p.Id == id);
    }

    public async Task<IEnumerable<Property>> GetByOwnerAsync(string ownerId)
    {
        return await context.Properties
            .Where(p => p.OwnerId == ownerId && p.IsActive)
            .ToListAsync();
    }

    public async Task<IEnumerable<Property>> GetByScopeAsync(HostScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        return await VisiblePropertiesInScope(scope).OrderBy(p => p.Name).ToListAsync();
    }

    public async Task<IEnumerable<Property>> GetByScopeAsync(HostScope scope, RentalMode mode)
    {
        ArgumentNullException.ThrowIfNull(scope);

        return await VisiblePropertiesInScope(scope)
            .Where(p => p.RentalMode == mode)
            .OrderBy(p => p.Name)
            .ToListAsync();
    }

    private IQueryable<Property> VisiblePropertiesInScope(HostScope scope)
    {
        var query = context.Properties.Where(p => p.OrgId == scope.OrgId && (p.IsActive ||
            context.OctorateListingMappings.Any(m => m.OrgId == p.OrgId && m.PropertyId == p.Id &&
                m.Status == OctorateMappingStatus.Confirmed))).InScope(scope);

        return query;
    }

    public async Task<PropertySiteMedia> GetSiteMediaAsync(Guid propertyId, CancellationToken cancellationToken = default)
    {
        var plans = await context.PropertyFloorPlans.AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(f => f.PropertyId == propertyId)
            .OrderBy(f => f.Level).ThenBy(f => f.Position).ThenBy(f => f.CreatedAt)
            .ToListAsync(cancellationToken);
        var pois = await context.PropertyPois.AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(p => p.PropertyId == propertyId)
            .OrderBy(p => p.Position)
            .ToListAsync(cancellationToken);
        return new PropertySiteMedia(plans, pois);
    }

    public async Task<IEnumerable<Property>> GetAllAsync()
    {
        return await context.Properties
            .Where(p => p.IsActive)
            .ToListAsync();
    }

    public async Task<IEnumerable<Property>> SearchAsync(string? city, int? bedrooms, decimal? maxPrice)
    {
        return await GetSearchQueryable(
                new PublicPropertySearchCriteria { City = city, MinBedrooms = bedrooms, MaxPrice = maxPrice })
            .ToListAsync();
    }

    public IQueryable<Property> GetSearchQueryable(PublicPropertySearchCriteria criteria, Guid? orgId = null)
    {
        ArgumentNullException.ThrowIfNull(criteria);

        // The site of an inactive org does not resolve (OrgService.GetPublicBySlugAsync): its properties are not offered
        // either, otherwise a search result would lead to a "site not found" page (BK-20).
        var query = context.Properties.AsQueryable()
            .Where(PublicListing.IsPublished)
            .OnBookingSites(context, configuration);

        if (orgId.HasValue)
            query = query.Where(p => p.OrgId == orgId.Value);

        if (!string.IsNullOrWhiteSpace(criteria.City))
        {
            var city = criteria.City.Trim().ToLower();
            query = query.Where(p => p.City.ToLower().Contains(city));
        }

        if (criteria.MinBedrooms.HasValue)
            query = query.Where(p => p.Bedrooms >= criteria.MinBedrooms.Value);

        if (criteria.MinBathrooms.HasValue)
            query = query.Where(p => p.Bathrooms >= criteria.MinBathrooms.Value);

        if (criteria.Guests.HasValue)
            query = query.Where(p => p.MaxGuests >= criteria.Guests.Value);

        if (criteria.MinPrice.HasValue)
            query = query.Where(p => p.NightlyRate >= criteria.MinPrice.Value);

        if (criteria.MaxPrice.HasValue)
            query = query.Where(p => p.NightlyRate <= criteria.MaxPrice.Value);

        return query;
    }

    public async Task<Property> AddAsync(Property property)
    {
        context.Properties.Add(property);
        await context.SaveChangesAsync();
        return property;
    }

    public async Task<Property> UpdateAsync(Property property)
    {
        var entry = context.Entry(property);
        var checkInToChanged = entry.Property(p => p.CheckInTo).OriginalValue != property.CheckInTo;
        var regionalCodeChanged = entry.Property(p => p.RegionalCode).OriginalValue != property.RegionalCode;
        var standardOccupancyChanged = entry.Property(p => p.StandardOccupancy).OriginalValue != property.StandardOccupancy;
        var minimumOccupancyChanged = entry.Property(p => p.MinimumOccupancy).OriginalValue != property.MinimumOccupancy;
        var lateArrivalUntilChanged = entry.Property(p => p.LateArrivalUntil).OriginalValue != property.LateArrivalUntil;
        var lateArrivalExtraChanged = entry.Property(p => p.LateArrivalExtraId).OriginalValue != property.LateArrivalExtraId;
        var pauseChanged = entry.Property(p => p.IsPaused).OriginalValue != property.IsPaused;
        if (pauseChanged)
        {
            try
            {
                await using var slot = property.IsPaused ? null : await PropertyActivationCapacity.ReserveAsync(
                    context, property.OrgId, property.Id, unpausing: true, CancellationToken.None);
                await context.SaveChangesAsync();
                if (slot is not null)
                    await slot.CommitAsync();
                return property;
            }
            catch (DomainForbiddenException)
            {
                // Do not leave a refused unpause pending for a later save in this scope.
                await entry.ReloadAsync();
                throw;
            }
        }

        context.Properties.Update(property);
        // A stale edit must never reactivate a paused, inactive or deleted property.
        entry.Property(p => p.IsActive).IsModified = false;
        entry.Property(p => p.IsPaused).IsModified = false;
        entry.Property(p => p.PausedAt).IsModified = false;
        entry.Property(p => p.IsTestData).IsModified = false;
        entry.Property(p => p.IsDeleted).IsModified = false;
        entry.Property(p => p.DeletedAt).IsModified = false;
        context.Entry(property).Property(p => p.PhotoUrls).IsModified = false;
        // The rental mode is written when the property is created and by the scheduled mode change (PM-01, PM-02), never
        // by a generic save: a copy of the row read earlier must not put back an older mode, and the update of the other
        // fields cannot skip the checks the mode change makes on the stays and the leases.
        context.Entry(property).Property(p => p.RentalMode).IsModified = false;
        // The person in charge is written only by OrgPropertyAccessService, under the org's people lock (AM-03): when it is set,
        // and when the access to the property is taken away (AM-03b). A save of the other fields, from a copy of the row read
        // earlier, must never put back the name of a person who has lost the property in the meantime.
        context.Entry(property).Property(p => p.ResponsibleUserId).IsModified = false;
        // The site profile is written only by PropertySiteProfileService (DB-11a) and the alternative text and size of the photos by the photo
        // services, under the property's photo lock: a save of the other fields, from a copy of the row read earlier, must never put back an older
        // profile or the text of a photo that has just been deleted.
        context.Entry(property).Property(p => p.FloorLevel).IsModified = false;
        context.Entry(property).Property(p => p.RenovatedYear).IsModified = false;
        context.Entry(property).Property(p => p.EnergyClass).IsModified = false;
        context.Entry(property).Property(p => p.EnergyIndex).IsModified = false;
        context.Entry(property).Property(p => p.AreaKind).IsModified = false;
        context.Entry(property).Property(p => p.ChildrenWelcome).IsModified = false;
        // The property sheet now edits the check-in-until time: only a value this save changed is written, never a stale copy.
        context.Entry(property).Property(p => p.CheckInTo).IsModified = checkInToChanged;
        context.Entry(property).Property(p => p.RegionalCode).IsModified = regionalCodeChanged;
        context.Entry(property).Property(p => p.StandardOccupancy).IsModified = standardOccupancyChanged;
        context.Entry(property).Property(p => p.MinimumOccupancy).IsModified = minimumOccupancyChanged;
        context.Entry(property).Property(p => p.LateArrivalUntil).IsModified = lateArrivalUntilChanged;
        context.Entry(property).Property(p => p.LateArrivalExtraId).IsModified = lateArrivalExtraChanged;
        // Archived and unarchived only by the dedicated actions, which check the stays to come under the property lock.
        context.Entry(property).Property(p => p.ArchivedAt).IsModified = false;
        context.Entry(property).Property(p => p.VideoUrl).IsModified = false;
        context.Entry(property).Property(p => p.TourUrl).IsModified = false;
        context.Entry(property).Property(p => p.SiteProfileJson).IsModified = false;
        context.Entry(property).Property(p => p.PhotoAltJson).IsModified = false;
        await context.SaveChangesAsync();
        return property;
    }

    public async Task<PropertySoftDeleteOutcome> SoftDeleteAsync(
        Guid id,
        DateTime deletedAtUtc,
        DateTime todayInRome,
        CancellationToken cancellationToken = default)
    {
        // Soft delete (PC-05, A2-18): the row stays for fiscal history (tourist tax, CIN, cedolare secca), just
        // excluded from every normal read by the SoftDelete query filter. Never Remove() it.
        // The property's booking lock (BookingRepository.AddAsync/UpdateAsync, BK-04) makes the "no stay to come"
        // check and the delete atomic with respect to a booking being created on the same property.
        var isPostgres = string.Equals(context.Database.ProviderName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.Ordinal);
        await using var transaction = isPostgres && context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await BookingRepository.LockPropertyDatesAsync(context, id, cancellationToken);

        var property = await context.Properties.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (property is null)
            return PropertySoftDeleteOutcome.NotFound;

        var todayStart = RomeCalendar.StartOfDayUtc(todayInRome);
        var hasUpcomingStay = await context.Bookings.AnyAsync(
            b => b.PropertyId == id
                && (b.Status == BookingStatus.Pending || b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn)
                && b.CheckOutDate >= todayStart,
            cancellationToken);
        if (hasUpcomingStay)
            return PropertySoftDeleteOutcome.HasUpcomingStays;

        var hasActiveLease = await context.LeaseContracts.AnyAsync(
            LeaseOccupancy.RunsOnOrAfter(id, todayStart),
            cancellationToken);
        if (hasActiveLease)
            return PropertySoftDeleteOutcome.HasActiveLeases;

        // The row of the property stays, so no cascade takes away what the agents keep to on it. A save of the strategy under way finishes first: it would write its limits again after this removal.
        await PostgresAdvisoryLocks.BeginLockedTransactionAsync(context, cancellationToken, (PostgresAdvisoryLocks.Scope.OrgRevenueStrategy, property.OrgId.ToString("N")));
        context.PropertyRevenueLimits.RemoveRange(await context.PropertyRevenueLimits.Where(l => l.PropertyId == id).ToListAsync(cancellationToken));
        context.RevenuePeriodProperties.RemoveRange(await context.RevenuePeriodProperties.Where(l => l.PropertyId == id).ToListAsync(cancellationToken));

        property.IsDeleted = true;
        property.DeletedAt = deletedAtUtc;
        property.UpdatedAt = deletedAtUtc;
        await context.SaveChangesAsync(cancellationToken);

        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        return PropertySoftDeleteOutcome.Deleted;
    }

    public async Task<bool> ExistsAsync(Guid id)
    {
        return await context.Properties.AnyAsync(p => p.Id == id);
    }

    public async Task<Guid?> GetOrgIdAsync(Guid id)
    {
        return await context.Properties
            .Where(p => p.Id == id)
            .Select(p => (Guid?)p.OrgId)
            .FirstOrDefaultAsync();
    }

    public async Task<Property?> GetPropertyDetailAsync(Guid id)
    {
        return await context.Properties
            .Include(p => p.PropertyDocuments)
            .Include(p => p.OtaIntegrations)
            .Include(p => p.Bookings)
            .Include(p => p.PricingAdapterConfig)
            .FirstOrDefaultAsync(p => p.Id == id && (p.IsActive ||
                context.OctorateListingMappings.Any(m => m.OrgId == p.OrgId && m.PropertyId == p.Id &&
                    m.Status == OctorateMappingStatus.Confirmed)));
    }

    public async Task<IEnumerable<Property>> GetByScopeForComplianceAsync(HostScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        // Short-rent properties only (PM-01): a long-term property has no CIN obligation (D.L. 145/2023 is about short stays).
        var query = context.Properties.Where(PropertyRentalModeRules.IsShortRent).Where(p => p.OrgId == scope.OrgId).InScope(scope);

        return await query.OrderBy(p => p.Name).ToListAsync();
    }

    public async Task<bool> CinCodeExistsOnOtherPropertyAsync(string cinCode, Guid excludePropertyId)
    {
        return await context.Properties.AnyAsync(p =>
            p.CinCode == cinCode && p.Id != excludePropertyId);
    }

    public async Task<bool> SlugExistsInOrgAsync(Guid orgId, string slug, Guid? excludePropertyId = null)
    {
        var query = context.Properties.Where(p => p.OrgId == orgId && p.Slug == slug);
        if (excludePropertyId.HasValue)
            query = query.Where(p => p.Id != excludePropertyId.Value);
        return await query.AnyAsync();
    }

    public async Task<IReadOnlyList<CancellationPolicy>> GetCancellationPoliciesAsync()
    {
        return await context.CancellationPolicies
            .AsNoTracking()
            .OrderBy(p => p.Name)
            .ToListAsync();
    }

    public async Task<bool> CancellationPolicyExistsAsync(Guid id)
    {
        return await context.CancellationPolicies.AnyAsync(p => p.Id == id);
    }
}
