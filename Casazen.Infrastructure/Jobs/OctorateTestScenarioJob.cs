using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Octorate;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Jobs;

public enum OctorateTestAction
{
    ChannelReservation = 1,
    ReservationChange = 2,
    ReservationCancel = 3,
    CalendarValues = 4,
    Descriptions = 5,
    Photo = 6,
    ReadReservation = 7,
    ReadCalendar = 8,
    HostBlock = 9,
    HostUnblock = 10,
    HostDayRules = 11,
    PhotoRemove = 12,
    RawReads = 13,
    AmenityCatalog = 14,
}

public sealed record OctorateTestScenario
{
    public OctorateTestAction Action { get; init; }

    public Guid OrgId { get; init; }

    public Guid PropertyId { get; init; }

    public int? ChannelId { get; init; }

    public string? Reference { get; init; }

    public string? ChannelReference { get; init; }

    public string? ReservationId { get; init; }

    public DateOnly? From { get; init; }

    public DateOnly? To { get; init; }

    public int? Guests { get; init; }

    public decimal? Amount { get; init; }

    public int? MinStay { get; init; }

    public int? Availability { get; init; }

    public string? Language { get; init; }

    public string? Text { get; init; }

    public Guid? BlockId { get; init; }

    public bool ClearRules { get; init; }
}

// Does on Octorate what a portal or a person on Octorate's panel would do, so the two-way sync can be proven without a portal.
// Started by hand only, and only on Octorate's test environment: it writes reservations and prices on the real structure.
public class OctorateTestScenarioJob(
    AppDbContext db,
    IOctorateApiClient client,
    IOctorateOrgScope orgScope,
    IOctorateBookingTargets targets,
    IBackgroundTenantScope tenantScope,
    IPropertyPhotoService photos,
    ICalendarBlockService blocks,
    ICalendarChangeService calendarChanges,
    IHttpClientFactory httpClients,
    IFeatureFlags featureFlags,
    IHostEnvironment hostEnvironment,
    ILogger<OctorateTestScenarioJob> logger)
{
    private const string Tenant = AppDbContext.TenantQueryFilter;

    private const string TestBookerFirstName = "Test";

    private const string TestBookerLastName = "Scenario";

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(OctorateTestScenario scenario, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        if (!featureFlags.IsEnabled(FeatureFlags.OctorateConnector) || !featureFlags.IsEnabled(FeatureFlags.OctorateTestScenarios))
        {
            logger.LogWarning("Octorate test scenario {Action}: the scenarios are off", scenario.Action);
            return;
        }

        if (OctorateEnvironments.Of(hostEnvironment) != OctorateEnvironment.Test || !await LinkedOnTestAsync(scenario, ct))
        {
            logger.LogWarning(
                "Octorate test scenario {Action}: property {PropertyId} of org {OrgId} is not linked on Octorate's test environment",
                scenario.Action, scenario.PropertyId, scenario.OrgId);
            return;
        }

        tenantScope.EnterOrg(scenario.OrgId);
        using var scope = orgScope.Use(scenario.OrgId);
        var lookup = await targets.LookupAsync(scenario.PropertyId, ct);
        if (lookup.Target is not { } target)
        {
            logger.LogWarning("Octorate test scenario {Action}: property {PropertyId} has no Octorate room ({Gap})", scenario.Action, scenario.PropertyId, lookup.Gap);
            return;
        }

        switch (scenario.Action)
        {
            case OctorateTestAction.ChannelReservation:
                await CreateReservationAsync(scenario, target, ct);
                break;
            case OctorateTestAction.ReservationChange:
                await ChangeReservationAsync(scenario, target, ct);
                break;
            case OctorateTestAction.ReservationCancel:
                await client.CancelReservationAsync(target, Required(scenario.ReservationId, nameof(scenario.ReservationId)), ct);
                await LogReservationAsync(scenario.Action, target, scenario.ReservationId!, ct);
                break;
            case OctorateTestAction.CalendarValues:
                await WriteCalendarAsync(scenario, target, ct);
                break;
            case OctorateTestAction.Descriptions:
                await WriteDescriptionAsync(scenario, target, ct);
                break;
            case OctorateTestAction.Photo:
                await AddPhotoAsync(scenario, ct);
                break;
            case OctorateTestAction.ReadReservation:
                await LogReservationAsync(scenario.Action, target, Required(scenario.ReservationId, nameof(scenario.ReservationId)), ct);
                break;
            case OctorateTestAction.ReadCalendar:
                await LogCalendarAsync(scenario, target, ct);
                break;
            case OctorateTestAction.HostBlock:
                await BlockAsync(scenario, ct);
                break;
            case OctorateTestAction.HostUnblock:
                await blocks.DeleteAsync(Required(scenario.BlockId, nameof(scenario.BlockId)), ct);
                logger.LogInformation("Octorate test scenario {Action}: block {BlockId} removed", scenario.Action, scenario.BlockId);
                break;
            case OctorateTestAction.HostDayRules:
                await SetDayRulesAsync(scenario, ct);
                break;
            case OctorateTestAction.PhotoRemove:
                var gallery = await photos.DeleteAsync(scenario.PropertyId, Required(scenario.Text, nameof(scenario.Text)), ct);
                logger.LogInformation("Octorate test scenario {Action}: property {PropertyId} has {Count} photos", scenario.Action, scenario.PropertyId, gallery.Count);
                break;
            case OctorateTestAction.RawReads:
                await LogRawReadsAsync(scenario, target, ct);
                break;
            case OctorateTestAction.AmenityCatalog:
                await CompareAmenityCatalogAsync(scenario.Action, ct);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario.Action, "Unknown test action.");
        }
    }

    private Task<bool> LinkedOnTestAsync(OctorateTestScenario scenario, CancellationToken ct) =>
        db.OctorateListingMappings
            .IgnoreQueryFilters([Tenant])
            .AsNoTracking()
            .Where(m => m.OrgId == scenario.OrgId && m.PropertyId == scenario.PropertyId && m.Status == OctorateMappingStatus.Confirmed)
            .Join(
                db.OctorateConnections.IgnoreQueryFilters([Tenant]).AsNoTracking(),
                m => m.ConnectionId,
                c => c.Id,
                (m, c) => c)
            .AnyAsync(c => c.Environment == OctorateEnvironment.Test && c.Status == OctorateConnectionStatus.Connected, ct);

    private async Task CreateReservationAsync(OctorateTestScenario scenario, OctorateBookingTarget target, CancellationToken ct)
    {
        var created = await client.CreateReservationAsync(
            target,
            new OctorateReservationCreate
            {
                ExternalReference = Required(scenario.Reference, nameof(scenario.Reference)),
                CheckIn = Required(scenario.From, nameof(scenario.From)),
                CheckOut = Required(scenario.To, nameof(scenario.To)),
                Guests = scenario.Guests ?? 2,
                Children = 0,
                RoomGross = Required(scenario.Amount, nameof(scenario.Amount)),
                BookerFirstName = TestBookerFirstName,
                BookerLastName = TestBookerLastName,
                ChannelId = Required(scenario.ChannelId, nameof(scenario.ChannelId)),
                ChannelReference = scenario.ChannelReference,
            },
            ct);
        await LogReservationAsync(scenario.Action, target, created.Id, ct);
    }

    private async Task ChangeReservationAsync(OctorateTestScenario scenario, OctorateBookingTarget target, CancellationToken ct)
    {
        var reservationId = Required(scenario.ReservationId, nameof(scenario.ReservationId));
        await client.UpdateReservationAsync(
            target,
            reservationId,
            new OctorateReservationUpdate
            {
                CheckIn = Required(scenario.From, nameof(scenario.From)),
                CheckOut = Required(scenario.To, nameof(scenario.To)),
                Guests = scenario.Guests ?? 2,
                Children = 0,
                RoomGross = Required(scenario.Amount, nameof(scenario.Amount)),
            },
            ct);
        await LogReservationAsync(scenario.Action, target, reservationId, ct);
    }

    private async Task WriteCalendarAsync(OctorateTestScenario scenario, OctorateBookingTarget target, CancellationToken ct)
    {
        var from = Required(scenario.From, nameof(scenario.From));
        var to = scenario.To ?? from;
        var values = new OctorateCalendarValues(Availability: scenario.Availability, Price: scenario.Amount, MinStay: scenario.MinStay);
        if (values.IsEmpty)
            throw new ArgumentException("A calendar scenario writes at least one value.", nameof(scenario));

        // calendar/bulk names rooms, not the structure: the boundary takes the structure from the scope, as the push of CasaZen's calendar sets it.
        OctorateCalendarUpdateResult result;
        using (orgScope.UseAccommodation(target.AccommodationId))
            result = await client.UpdateCalendarAsync([new OctorateCalendarUpdate(target.ProductId, from, to, values)], ct);
        logger.LogInformation(
            "Octorate test scenario {Action}: room {Room} {From}..{To} availability {Availability} price {Price} min stay {MinStay}, processes {Processes}",
            scenario.Action, target.ProductId, from, to, values.Availability, values.Price, values.MinStay, string.Join(",", result.ProcessIds));
    }

    private async Task WriteDescriptionAsync(OctorateTestScenario scenario, OctorateBookingTarget target, CancellationToken ct)
    {
        var language = (scenario.Language ?? "IT").Trim().ToUpperInvariant();
        var text = Required(scenario.Text, nameof(scenario.Text));
        var held = await client.GetDescriptionsAsync(target.AccommodationId, target.ProductId, ct) ?? new OctorateDescriptions();
        var description = new Dictionary<string, string>(held.Description, StringComparer.OrdinalIgnoreCase) { [language] = text };
        await client.UpdateDescriptionsAsync(target.AccommodationId, target.ProductId, held with { Description = description }, ct);
        logger.LogInformation(
            "Octorate test scenario {Action}: description {Language} of room {Room} written, {Length} characters",
            scenario.Action, language, target.ProductId, text.Length);
    }

    // Stands for the host adding a photo in CasaZen: the image is one the property already shows, stored again in its own folder.
    private async Task AddPhotoAsync(OctorateTestScenario scenario, CancellationToken ct)
    {
        var source = Required(scenario.Text, nameof(scenario.Text));
        if (!Uri.TryCreate(source, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("The photo of a scenario is read from an https address.", nameof(scenario));

        var known = await db.Properties
            .IgnoreQueryFilters([Tenant])
            .AsNoTracking()
            .AnyAsync(p => p.Id == scenario.PropertyId && p.OrgId == scenario.OrgId && p.PhotoUrls.Contains(source), ct);
        if (!known)
            throw new ArgumentException("The photo of a scenario is one the property already shows.", nameof(scenario));

        var bytes = await httpClients.CreateClient().GetByteArrayAsync(address, ct);
        var (fileName, contentType) = ImageSignature.Detect(bytes.AsSpan(0, Math.Min(bytes.Length, ImageSignature.HeaderLength))) switch
        {
            "image/jpeg" => ("scenario.jpg", "image/jpeg"),
            "image/png" => ("scenario.png", "image/png"),
            "image/webp" => ("scenario.webp", "image/webp"),
            _ => throw new ArgumentException("The photo of a scenario is a JPEG, PNG or WebP image.", nameof(scenario)),
        };
        using var content = new MemoryStream(bytes);
        var file = new FormFile(content, 0, bytes.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType,
        };
        var gallery = await photos.AddAsync(scenario.PropertyId, [file], ct);
        logger.LogInformation(
            "Octorate test scenario {Action}: property {PropertyId} has {Count} photos, the last one {Photo}",
            scenario.Action, scenario.PropertyId, gallery.Count, gallery[^1]);
    }

    // The host's own actions go through the services of CasaZen's calendar, so what reaches Octorate is what a host would send.
    private async Task BlockAsync(OctorateTestScenario scenario, CancellationToken ct)
    {
        var from = Required(scenario.From, nameof(scenario.From));
        var to = Required(scenario.To, nameof(scenario.To));
        var change = await blocks.CreateTrackedAsync(
            new ManualBlockRequest(
                scenario.PropertyId,
                from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                to.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                CalendarBlockReason.Maintenance,
                "TEST scenario Octorate"),
            ct);
        logger.LogInformation(
            "Octorate test scenario {Action}: block {BlockId} {From}..{To}, calendar change {ProcessId} {State}",
            scenario.Action, change.Block.Id, from, to, change.ChangeProcessId, change.ChangeState);
    }

    private async Task SetDayRulesAsync(OctorateTestScenario scenario, CancellationToken ct)
    {
        var from = Required(scenario.From, nameof(scenario.From));
        var to = scenario.To ?? from;
        var patch = scenario.ClearRules
            ? new DayRulePatch(Price: FieldPatch<decimal>.Clear, MinNights: FieldPatch<int>.Clear)
            : new DayRulePatch(
                Price: scenario.Amount is { } price ? FieldPatch<decimal>.Set(price) : FieldPatch<decimal>.Keep,
                MinNights: scenario.MinStay is { } minStay ? FieldPatch<int>.Set(minStay) : FieldPatch<int>.Keep);
        if (patch.IsEmpty)
            throw new ArgumentException("A day rules scenario sets a price or a minimum stay, or clears them.", nameof(scenario));

        var result = await calendarChanges.ApplyAsync(
            new HostScope(scenario.OrgId),
            new CalendarChangeRequest([scenario.PropertyId], from, to, null, patch),
            null,
            ct);
        logger.LogInformation(
            "Octorate test scenario {Action}: {From}..{To} price {Price} min stay {MinStay} clear {Clear}, calendar change {ProcessId} {State}, {Changed} days changed",
            scenario.Action, from, to, scenario.Amount, scenario.MinStay, scenario.ClearRules, result.ProcessId, result.State, result.ChangedDays);
    }

    private async Task LogReservationAsync(OctorateTestAction action, OctorateBookingTarget target, string reservationId, CancellationToken ct)
    {
        var reservation = await client.GetReservationAsync(target, reservationId, ct);
        logger.LogInformation(
            "Octorate test scenario {Action}: reservation {ReservationId} refer {Refer} channel {ChannelId} status {Status} {CheckIn}..{CheckOut} guests {Guests} room gross {RoomGross} total gross {TotalGross} {Currency} updated {UpdatedAt}",
            action, reservation.Id, reservation.Refer, reservation.ChannelId, reservation.Status, reservation.CheckIn, reservation.CheckOut,
            reservation.TotalGuests, reservation.RoomGross, reservation.TotalGross, reservation.Currency, reservation.UpdatedAt?.ToString("O", CultureInfo.InvariantCulture));
    }

    private async Task LogCalendarAsync(OctorateTestScenario scenario, OctorateBookingTarget target, CancellationToken ct)
    {
        var from = Required(scenario.From, nameof(scenario.From));
        var to = scenario.To ?? from;
        var days = await client.GetCalendarAsync(target.AccommodationId, [target.ProductId], from, to, ct);
        foreach (var day in days.OrderBy(d => d.Date))
        {
            logger.LogInformation(
                "Octorate test scenario {Action}: room {Room} {Date} availability {Availability} price {Price} min stay {MinStay} stop sell {StopSell}",
                scenario.Action, day.ProductId, day.Date, day.Availability, day.Price, day.MinStay, day.StopSell);
        }
    }

    private async Task LogRawReadsAsync(OctorateTestScenario scenario, OctorateBookingTarget target, CancellationToken ct)
    {
        var preparationId = await db.OctoratePreparations.AsNoTracking()
            .Where(p => p.OrgId == scenario.OrgId && p.PropertyId == scenario.PropertyId && p.AccommodationId == target.AccommodationId
                        && p.Environment == OctorateEnvironment.Test && p.Status == OctoratePreparationStatus.Ready && p.EncryptedRefreshToken != null)
            .Select(p => (Guid?)p.Id)
            .FirstOrDefaultAsync(ct);
        var accommodation = Uri.EscapeDataString(target.AccommodationId);
        string[] paths =
        [
            "/rest/v1/api/configuration",
            $"/rest/v1/chat/{accommodation}/threads",
            $"/rest/v1/chat/{accommodation}/threads?offset=0&filterReadStatus=false",
        ];
        foreach (var path in paths)
        {
            await LogRawReadAsync(scenario.Action, path, null, ct);
            if (preparationId is not null)
                await LogRawReadAsync(scenario.Action, path, preparationId, ct);
        }
    }

    internal const string AmenityCatalogPath = "/rest/v1/meta/octorateAmenities";

    private async Task CompareAmenityCatalogAsync(OctorateTestAction action, CancellationToken ct)
    {
        var answer = await client.GetRawAsync(AmenityCatalogPath, null, ct);
        var comparison = answer.StatusCode == 200 ? AmenityCatalogCheck.Compare(answer.Body) : null;
        if (comparison is null)
        {
            logger.LogWarning(
                "Octorate test scenario {Action}: GET {Url} -> HTTP {Status}, request-id {RequestId}, no catalog read, body {Body}",
                action, answer.Url, answer.StatusCode, answer.RequestId ?? "none", Redacted(answer.Body));
            return;
        }

        logger.LogInformation(
            "Octorate test scenario {Action}: catalog of {Count} amenities with fields {Fields}; of the {Sent} ids CasaZen sends {Matched} match, "
            + "{MissingCount} are missing ({Missing}), {RenamedCount} carry another name ({Renamed})",
            action, comparison.CatalogCount, string.Join(",", comparison.ItemFields), comparison.Sent, comparison.Matched,
            comparison.Missing.Count, Describe(comparison.Missing), comparison.Renamed.Count, Describe(comparison.Renamed));

        static string Describe(IReadOnlyList<AmenityCatalogDifference> differences) => differences.Count == 0
            ? "none"
            : string.Join("; ", differences.Select(d => $"{d.Amenity} {d.OctorateId} expected '{d.Expected}' found '{d.Found}'"));
    }

    private async Task LogRawReadAsync(OctorateTestAction action, string path, Guid? preparationId, CancellationToken ct)
    {
        var answer = await client.GetRawAsync(path, preparationId, ct);
        logger.LogInformation(
            "Octorate test scenario {Action}: GET {Url} with Authorization: Bearer *** ({Token} token) -> HTTP {Status}, request-id {RequestId}, body {Body}",
            action, answer.Url, answer.StructureToken ? "structure creation" : "account", answer.StatusCode, answer.RequestId ?? "none", Redacted(answer.Body));
    }

    private static readonly string[] PersonalKeys =
        ["email", "mail", "phone", "mobile", "token", "secret", "password", "iban", "guest", "firstname", "lastname", "surname", "message", "text", "body"];

    private static readonly Regex EmailLike = new(@"[^\s""@]+@[^\s""@]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // The answers are pasted to Octorate's support: tokens, contact details and anything a guest wrote are hidden, the shape and the codes stay.
    internal static string Redacted(string body, int maxLength = 3000)
    {
        string text;
        try
        {
            text = JsonNode.Parse(body) switch
            {
                JsonObject error when IsOctorateError(error) => error.ToJsonString(),
                { } node => Mask(node)?.ToJsonString() ?? "null",
                null => body,
            };
        }
        catch (JsonException)
        {
            text = body;
        }

        text = EmailLike.Replace(text, "***");
        return text.Length > maxLength ? text[..maxLength] + "…" : text;
    }

    // An Octorate error carries only its exception type and why it refused: support needs that text, the email filter still runs over it.
    private static bool IsOctorateError(JsonObject node) =>
        node.Count <= 3
        && node.All(p => p.Key is "message" or "nested" or "type")
        && node["type"] is JsonValue type && type.TryGetValue<string>(out var name) && name.EndsWith("Exception", StringComparison.Ordinal)
        && node["message"] is null or JsonValue
        && node["nested"] is null or JsonArray { Count: 0 };

    private static JsonNode? Mask(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    obj[key] = IsPersonal(key) && obj[key] is not null ? JsonValue.Create("***") : Mask(obj[key]?.DeepClone());
                }

                return obj;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                    array[i] = Mask(array[i]?.DeepClone());
                return array;
            default:
                return node;
        }
    }

    private static bool IsPersonal(string key) =>
        string.Equals(key, "name", StringComparison.OrdinalIgnoreCase)
        || PersonalKeys.Any(word => key.Contains(word, StringComparison.OrdinalIgnoreCase));

    private static T Required<T>(T? value, string name)
        where T : struct =>
        value ?? throw new ArgumentException($"The scenario needs {name}.", name);

    private static string Required(string? value, string name) =>
        string.IsNullOrWhiteSpace(value) ? throw new ArgumentException($"The scenario needs {name}.", name) : value.Trim();
}
