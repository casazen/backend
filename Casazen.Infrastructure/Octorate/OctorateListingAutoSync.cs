using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.SiteProfile;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Photos;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Octorate;

/// <summary>
/// Keeps a listing CasaZen manages on Octorate (prepared by CasaZen, or declared new inventory) in step with CasaZen with nobody pressing a button.
/// A listing the owner already had on Octorate is never written here: its content goes only through the publication the person asks for.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Content.</b> What CasaZen would send (the accommodation, the descriptions, the rooms, the rules, the photos) is fingerprinted; a fingerprint
/// different from the one last sent is sent. A listing already published to channels is sent through a new publication of those channels, so the
/// channels get it too and their baselines move with it.</item>
/// <item><b>Changes made on Octorate.</b> The groups Octorate held right after the last send are the baseline. When CasaZen did not change since, a
/// group read differently was changed on Octorate: changed descriptions are taken into CasaZen (the later change wins); the accommodation and the rooms
/// cannot be taken, and are only logged. A listing with channels is left to the outside-change check, which asks the person.</item>
/// <item><b>Prices.</b> The base price, the weekend surcharge, the minimum stay and the applied seasonal prices are fingerprinted; a change records a
/// calendar change over the horizon, built at send time from the rules of each day. The calendar sent when the listing was linked counts as the first
/// send.</item>
/// </list>
/// </remarks>
public sealed class OctorateListingAutoSync(
    AppDbContext db,
    IOctorateApiClient client,
    IOctorateOrgScope orgScope,
    IContentPushService push,
    IOutsideChangeService outsideChanges,
    OctorateContentReader reader,
    ListingPhotoSync photoSync,
    PublicPhotoUrlService publicPhotos,
    ICalendarChangeRecorder calendar,
    IBackgroundJobClient jobs,
    IOptions<ListingChannelOptions> options,
    IOptions<OctorateCalendarOptions> calendarOptions,
    TimeProvider timeProvider,
    ILogger<OctorateListingAutoSync> logger)
{
    private const string Tenant = AppDbContext.TenantQueryFilter;

    internal static async Task<IReadOnlyList<(Guid OrgId, Guid PropertyId)>> ManagedTargetsAsync(
        AppDbContext db,
        OctorateEnvironment environment,
        CancellationToken ct,
        Guid? orgId = null,
        Guid? propertyId = null)
    {
        var mapped = await OctorateBookingRuns.ListMappedPropertiesAsync(db, environment, ct, orgId, propertyId);
        if (mapped.Count == 0)
            return [];

        var ids = mapped.Select(m => m.PropertyId).ToList();
        var prepared = await db.OctoratePreparations
            .IgnoreQueryFilters([Tenant])
            .AsNoTracking()
            .Where(p => ids.Contains(p.PropertyId) && p.Environment == environment && p.Status == OctoratePreparationStatus.Ready)
            .Select(p => p.PropertyId)
            .ToListAsync(ct);
        var declaredNew = await db.OctorateInventoryIntents
            .IgnoreQueryFilters([Tenant])
            .AsNoTracking()
            .Where(i => i.PropertyId != null && ids.Contains(i.PropertyId.Value) && i.Scenario == OctorateInventoryScenario.NewInventory)
            .Select(i => i.PropertyId!.Value)
            .ToListAsync(ct);

        var managed = prepared.Concat(declaredNew).ToHashSet();
        return [.. mapped.Where(m => managed.Contains(m.PropertyId)).Select(m => (m.OrgId, m.PropertyId))];
    }

    public async Task SyncAsync(Guid orgId, Guid propertyId, CancellationToken ct)
    {
        var mapping = await db.OctorateListingMappings
            .IgnoreQueryFilters([Tenant])
            .FirstOrDefaultAsync(
                m => m.OrgId == orgId && m.PropertyId == propertyId && m.Status == OctorateMappingStatus.Confirmed && m.OctorateProductId != null,
                ct);
        if (mapping is null)
            return;

        var property = await LoadPropertyAsync(orgId, propertyId, ct);
        if (property is null)
            return;

        // Prices go first: they are only recorded here and sent by the calendar process, so a content send Octorate fails cannot hold them back.
        await SyncRatesAsync(mapping, property, ct);
        await SyncContentAsync(mapping, property, ct);
    }

    private async Task SyncContentAsync(OctorateListingMapping mapping, Property property, CancellationToken ct)
    {
        var fingerprint = await ContentFingerprintAsync(property, ct);
        var hasChannels = await db.ListingChannelStates.IgnoreQueryFilters([Tenant]).AnyAsync(s => s.PropertyId == property.Id, ct);

        if (fingerprint != mapping.ContentSyncedHash)
        {
            if (hasChannels)
            {
                var channels = await push.RepublishAsync(property.Id, ct);
                if (channels.Count > 0)
                    await MarkContentSentAsync(mapping, fingerprint, baseline: null, ct);
                return;
            }

            await SendContentAsync(mapping, property, fingerprint, ct);
            return;
        }

        if (hasChannels)
            return;

        var baseline = ListingChannelBaseline.Parse(mapping.OctorateContentHashesJson);
        if (!baseline.HasBaseline)
            return;

        await TakeOutsideChangesAsync(mapping, property, baseline, ct);
    }

    private async Task SendContentAsync(OctorateListingMapping mapping, Property property, string fingerprint, CancellationToken ct)
    {
        var accommodation = mapping.OctorateAccommodationId;
        var product = mapping.OctorateProductId!;
        var refused = new List<string>();
        IReadOnlyDictionary<string, string> hashes;
        using (orgScope.Use(property.OrgId))
        {
            var document = SitePropertyProfileJson.Parse(property.SiteProfileJson);
            await ContentPushService.PushGroupsAsync(
                db, client, options.Value, property, document, accommodation, product, ct, skipRejected: refused.Add);
            await photoSync.SendAsync(property, accommodation, ct);
            hashes = await reader.ReadAsync(accommodation, product, ct);
        }

        await MarkContentSentAsync(mapping, fingerprint, hashes, ct);
        if (refused.Count > 0)
        {
            logger.LogWarning(
                "Octorate auto sync: property {PropertyId} of org {OrgId}, groups refused by Octorate and left as they are there: {Groups}",
                property.Id, property.OrgId, string.Join(',', refused));
        }

        logger.LogInformation(
            "Octorate auto sync: the content of property {PropertyId} of org {OrgId} was sent to accommodation {AccommodationId}",
            property.Id, property.OrgId, accommodation);
    }

    private async Task TakeOutsideChangesAsync(OctorateListingMapping mapping, Property property, ListingChannelBaseline baseline, CancellationToken ct)
    {
        IReadOnlyDictionary<string, string> current;
        OctorateDescriptions? held = null;
        IReadOnlyList<string> changed;
        using (orgScope.Use(property.OrgId))
        {
            current = await reader.ReadAsync(mapping.OctorateAccommodationId, mapping.OctorateProductId!, ct);
            changed = baseline.Differences(current);
            if (changed.Count == 0)
                return;

            if (changed.Contains(ListingContentGroups.Descriptions))
                held = await client.GetDescriptionsAsync(mapping.OctorateAccommodationId, mapping.OctorateProductId!, ct);
        }

        var taken = held is not null && await outsideChanges.AdoptDescriptionsAsync(property.OrgId, property.Id, held, ct);
        if (held is not null && !taken)
        {
            logger.LogWarning(
                "Octorate auto sync: property {PropertyId} of org {OrgId} changed descriptions on Octorate but they were not taken into CasaZen",
                property.Id,
                property.OrgId);
            return;
        }

        var fingerprint = mapping.ContentSyncedHash;
        if (taken && await LoadPropertyAsync(property.OrgId, property.Id, ct) is { } updated)
            fingerprint = await ContentFingerprintAsync(updated, ct);

        await MarkContentSentAsync(mapping, fingerprint!, current, ct);
        logger.LogInformation(
            "Octorate auto sync: property {PropertyId} of org {OrgId} was changed on Octorate (groups {Groups}), descriptions taken: {Taken}",
            property.Id, property.OrgId, string.Join(',', changed), taken);
    }

    private async Task MarkContentSentAsync(
        OctorateListingMapping mapping,
        string fingerprint,
        IReadOnlyDictionary<string, string>? baseline,
        CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        mapping.ContentSyncedHash = fingerprint;
        mapping.ContentSyncedAt = now;
        if (baseline is not null)
            mapping.OctorateContentHashesJson = new ListingChannelBaseline(baseline, null, []).ToJson();
        mapping.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    private async Task SyncRatesAsync(OctorateListingMapping mapping, Property property, CancellationToken ct)
    {
        var applied = await db.SeasonalPriceSuggestions
            .IgnoreQueryFilters([Tenant])
            .AsNoTracking()
            .Where(s => s.OrgId == property.OrgId && s.PropertyId == property.Id && s.AppliedPrice != null)
            .OrderBy(s => s.StayDate)
            .Select(s => new { s.StayDate, s.AppliedPrice })
            .ToListAsync(ct);
        var form = new JsonObject
        {
            ["nightly"] = Amount(property.NightlyRate),
            ["weekend"] = Amount(property.WeekendSurchargePercent),
            ["minNights"] = property.MinNights,
            ["seasonal"] = new JsonArray([.. applied.Select(a => (JsonNode)new JsonArray(
                a.StayDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Amount(a.AppliedPrice!.Value)))]),
        };
        var fingerprint = OctorateContentReader.HashOf(form.ToJsonString());
        if (fingerprint == mapping.RatesSyncedHash)
            return;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (mapping.RatesSyncedHash is null && await WasPublishedAtLinkAsync(property, ct))
        {
            mapping.RatesSyncedHash = fingerprint;
            mapping.RatesSyncedAt = now;
            await db.SaveChangesAsync(ct);
            return;
        }

        var first = timeProvider.TodayInRomeAsDateOnly();
        var record = await calendar.RecordAsync(
            CalendarChangeKind.DayRules,
            [new CalendarWindow(property.Id, first, first.AddDays(calendarOptions.Value.Horizon - 1))],
            null,
            JsonSerializer.Serialize(new { origin = "octorate-auto-sync" }),
            ct);
        mapping.RatesSyncedHash = fingerprint;
        mapping.RatesSyncedAt = now;
        mapping.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        if (record.NeedsRun)
            jobs.Enqueue<CalendarChangeProcessJob>(job => job.RunAsync(record.ProcessId, CancellationToken.None));
        logger.LogInformation(
            "Octorate auto sync: the prices of property {PropertyId} of org {OrgId} changed, calendar change {ProcessId} recorded",
            property.Id, property.OrgId, record.ProcessId);
    }

    // The calendar sent when the listing was linked already carries the prices of that moment: the first fingerprint is a baseline, not a change.
    private Task<bool> WasPublishedAtLinkAsync(Property property, CancellationToken ct) =>
        db.CalendarChangeChunks
            .IgnoreQueryFilters([Tenant])
            .AnyAsync(
                c => c.OrgId == property.OrgId
                     && c.PropertyId == property.Id
                     && db.CalendarChangeProcesses.Any(p => p.Id == c.ProcessId && p.Kind == CalendarChangeKind.Publication),
                ct);

    private async Task<string> ContentFingerprintAsync(Property property, CancellationToken ct)
    {
        var document = SitePropertyProfileJson.Parse(property.SiteProfileJson);
        var rooms = await db.PropertyRooms.IgnoreQueryFilters([Tenant]).AsNoTracking().Where(r => r.PropertyId == property.Id).ToListAsync(ct);
        var settings = options.Value;
        var form = new JsonObject
        {
            ["property"] = JsonSerializer.SerializeToNode(OctorateContentMapper.PropertyUpdate(property)),
            ["descriptions"] = OctorateContentReader.DescriptionsForm(OctorateContentMapper.Descriptions(property, document)),
            ["rooms"] = OctorateContentReader.RoomsForm(OctorateContentMapper.Rooms(rooms)),
            // The body as it is sent, so a change of what is sent for the same rules sends them once more.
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

    private Task<Property?> LoadPropertyAsync(Guid orgId, Guid propertyId, CancellationToken ct) =>
        db.Properties.IgnoreQueryFilters([Tenant]).AsNoTracking().FirstOrDefaultAsync(p => p.Id == propertyId && p.OrgId == orgId, ct);

    private static string Amount(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);
}
