using Casazen.Core.Features;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Properties.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Properties.Services;

public sealed class PropertyCompletenessService(
    AppDbContext db,
    IFeatureFlags features,
    IConfiguration configuration,
    TimeProvider? timeProvider = null) : IPropertyCompletenessService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<PropertyCompletenessReport?> GetAsync(Guid orgId, Guid propertyId, CancellationToken ct = default)
    {
        var property = await db.Properties.AsNoTracking()
            .Where(p => p.Id == propertyId && p.OrgId == orgId)
            .Select(p => new
            {
                p.Id,
                p.Name,
                p.Address,
                p.MaxGuests,
                p.ShortCode,
                p.Description,
                Photos = p.PhotoUrls.Count,
                Amenities = p.Amenities.Count,
                p.NightlyRate,
                p.CheckInFrom,
                p.CheckInTo,
                p.CheckOutBy,
                p.Country,
                p.CinCode,
            })
            .FirstOrDefaultAsync(ct);
        if (property is null)
            return null;

        var now = _clock.GetUtcNow().UtcDateTime;
        var rooms = await db.PropertyRooms.CountAsync(r => r.PropertyId == propertyId, ct);
        var owners = await db.PropertyOwnerships.CountAsync(
            o => o.PropertyId == propertyId && o.OwnershipStart <= now && (o.OwnershipEnd == null || o.OwnershipEnd > now), ct);
        var accessFields = await PropertyAccessFieldCount.CountAsync(db, propertyId, ct);
        var police = await db.PropertyQuesturaCredentials.AnyAsync(c => c.PropertyId == propertyId, ct);
        var cleaning = await db.PropertyCleaningSetups.AnyAsync(c => c.PropertyId == propertyId, ct);
        var templates = await db.MessageTemplates.CountAsync(t => t.OrgId == orgId, ct);
        var channels = await db.OctorateListingMappings.CountAsync(
                m => m.PropertyId == propertyId && m.Status == Casazen.Core.Entities.Enums.OctorateMappingStatus.Confirmed, ct)
            + await db.PropertyICalFeeds.CountAsync(f => f.PropertyId == propertyId, ct);
        var modules = (await CommercialModuleAccess.ResolveAsync(db, orgId, configuration, ct)).Modules;

        return PropertyCompleteness.Evaluate(new PropertyCompletenessFacts(
            property.Id, property.Name, property.Address, property.MaxGuests, property.ShortCode,
            features.IsEnabled(FeatureFlags.PlannerCompact), property.Description, property.Photos, rooms, property.Amenities,
            property.NightlyRate, property.CheckInFrom, property.CheckInTo, property.CheckOutBy, accessFields, owners,
            property.Country, property.CinCode, police, cleaning, templates, channels, modules));
    }
}
