using System.Text.Json;
using System.Text.Json.Nodes;
using Casazen.Core.Entities;
using Casazen.Core.Options;
using Casazen.Core.SiteProfile;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Photos;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Octorate;

internal static class OctorateListingContentFingerprint
{
    public static async Task<string> ForAsync(
        AppDbContext db,
        ListingChannelOptions settings,
        PublicPhotoUrlService publicPhotos,
        Property property,
        CancellationToken ct)
    {
        var document = SitePropertyProfileJson.Parse(property.SiteProfileJson);
        var rooms = await db.PropertyRooms.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking().Where(r => r.PropertyId == property.Id).ToListAsync(ct);
        var form = new JsonObject
        {
            ["property"] = JsonSerializer.SerializeToNode(OctorateContentMapper.PropertyUpdate(property)),
            ["descriptions"] = OctorateContentReader.DescriptionsForm(OctorateContentMapper.Descriptions(property, document)),
            ["rooms"] = OctorateContentReader.RoomsForm(OctorateContentMapper.Rooms(rooms)),
            ["rules"] = OctorateContentRequests.ReservationRulesBody(OctorateContentMapper.ReservationRules(property)),
            ["amenities"] = settings.SendAmenities
                ? new JsonArray([.. AmenityCatalogMapper.OctorateIds(property.Amenities).Order().Select(id => (JsonNode)JsonValue.Create(id)!)])
                : null,
            ["cancellation"] = settings.SendCancellationPolicy
                ? JsonSerializer.SerializeToNode(OctorateContentMapper.CancellationPolicy(property))
                : null,
            ["photos"] = new JsonArray([.. publicPhotos.ListingPhotoUrls(property).Select(url => (JsonNode)JsonValue.Create(url)!)]),
            ["stored"] = new JsonArray([.. property.PhotoUrls.Order(StringComparer.Ordinal).Select(url => (JsonNode)JsonValue.Create(url)!)]),
        };
        return OctorateContentReader.HashOf(form.ToJsonString());
    }

}
