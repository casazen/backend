using System.Text;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Octorate;

public sealed partial class OctorateApiClient
{
    private const int MaxPhotoUrlLength = 1000;

    public async Task<OctoratePropertyCreated> CreatePropertyAsync(OctoratePropertyCreate request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var json = OctorateContentRequests.PropertyCreateBody(request);

        var answer = await SendAsPlatformAsync(
            () => new HttpRequestMessage(HttpMethod.Post, Address("/rest/v2/accommodation")) { Content = JsonContent(json) },
            "accommodation-create",
            ct,
            OctorateContentRequests.TranslateCreateError);
        return OctorateContentRequests.ReadCreated(answer.Body) ?? throw new OctorateServerException(answer.StatusCode);
    }

    public async Task<string> CreateRoomAsync(string accommodationId, OctorateRoomCreate room, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(room);
        var accommodation = CheckedAccommodationId(accommodationId);
        var json = OctorateContentRequests.RoomCreateBody(accommodation, room);
        var answer = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, Address($"/rest/v3/roomrates/{Uri.EscapeDataString(accommodation)}")) { Content = JsonContent(json) },
            "room-create",
            ct);
        return OctorateContentRequests.ReadCreatedUnitId(answer.Body) ?? throw new OctorateServerException(answer.StatusCode);
    }

    // Only these two visibility flags are sent: the partial update leaves Octorate's own website and booking engine as they are.
    public async Task OpenRoomToCalendarAsync(string accommodationId, string roomId, CancellationToken ct)
    {
        var accommodation = CheckedAccommodationId(accommodationId);
        var room = CheckedId(roomId, nameof(roomId));
        await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Patch,
                Address($"/rest/v3/roomrates/{Uri.EscapeDataString(accommodation)}/{Uri.EscapeDataString(room)}"))
            { Content = JsonContent("""{"calendar":true,"manualReservations":true}""") },
            "room-open-calendar",
            ct);
    }

    public Task UpdateDescriptionsAsync(string accommodationId, string productId, OctorateDescriptions descriptions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(descriptions);
        if (descriptions.IsEmpty)
            throw new ArgumentException("A write of the descriptions sets at least one member.", nameof(descriptions));

        return PostContentAsync(accommodationId, productId, "descriptions", OctorateContentRequests.DescriptionsBody(descriptions), "content-descriptions", ct);
    }

    public async Task<OctorateDescriptions?> GetDescriptionsAsync(string accommodationId, string productId, CancellationToken ct)
    {
        var answer = await GetContentAsync(accommodationId, productId, "descriptions", "content-descriptions-read", ct);
        if (answer is null)
            return null;

        try
        {
            return OctorateContentRequests.ReadDescriptions(answer.Body);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new OctorateServerException(answer.StatusCode, ex);
        }
    }

    public async Task UpdateRoomsAsync(string accommodationId, string productId, IReadOnlyList<OctorateContentRoom> rooms, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rooms);

        foreach (var room in rooms)
            await PostContentAsync(accommodationId, productId, "rooms", OctorateContentRequests.RoomBody(room), "content-rooms", ct);
    }

    // Octorate support (2026-12-09): the subrooms are read from the room of Rooms & Rates; the read of the content part answers 404 by design.
    public async Task<IReadOnlyList<OctorateContentRoom>> GetContentRoomsAsync(string accommodationId, string productId, CancellationToken ct)
    {
        var accommodation = CheckedAccommodationId(accommodationId);
        var product = CheckedId(productId, nameof(productId));
        OctorateAnswer answer;
        try
        {
            answer = await SendAsync(
                () => new HttpRequestMessage(
                    HttpMethod.Get,
                    Address($"/rest/v3/roomrates/{Uri.EscapeDataString(accommodation)}?ids%5B%5D={Uri.EscapeDataString(product)}&fields=id,subRooms")),
                "content-rooms-read",
                ct);
        }
        catch (OctorateNotFoundException)
        {
            return [];
        }

        try
        {
            return OctorateContentRequests.ReadSubRooms(answer.Body, product);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new OctorateServerException(answer.StatusCode, ex);
        }
    }

    // Octorate support (2026-12-09): the amenities of a room are written on the room of Rooms & Rates, with the ids of the meta catalog.
    public async Task UpdateAmenitiesAsync(string accommodationId, string productId, IReadOnlyCollection<long> amenityIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(amenityIds);
        if (amenityIds.Count == 0)
            throw new ArgumentException("A write of the amenities names at least one.", nameof(amenityIds));

        var accommodation = CheckedAccommodationId(accommodationId);
        var product = CheckedId(productId, nameof(productId));
        await SendAsync(
            () => new HttpRequestMessage(
                HttpMethod.Patch,
                Address($"/rest/v3/roomrates/{Uri.EscapeDataString(accommodation)}/{Uri.EscapeDataString(product)}"))
            { Content = JsonContent(OctorateContentRequests.AmenitiesBody(amenityIds)) },
            "content-amenities",
            ct);
    }

    public Task UpdateReservationRulesAsync(string accommodationId, string productId, OctorateReservationRules rules, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (rules.IsEmpty)
            throw new ArgumentException("A write of the rules sets at least one member.", nameof(rules));

        // The POST of this part replaces every setting and clears the ones not given (the welcome message, the instant booking options the owner set on
        // Octorate); the PATCH keeps them, which is what a rule the host never declared needs.
        return SendContentAsync(
            HttpMethod.Patch, accommodationId, productId, "reservation", OctorateContentRequests.ReservationRulesBody(rules), "content-reservation", ct);
    }

    public Task UpdateCancellationPolicyAsync(string accommodationId, string productId, OctorateCancellationPolicy policy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return PostContentAsync(accommodationId, productId, "cancellation", OctorateContentRequests.CancellationBody(policy), "content-cancellation", ct);
    }

    public async Task<OctorateChannelPush> PushChannelAsync(string accommodationId, string productId, OctorateChannelTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var accommodation = CheckedAccommodationId(accommodationId);
        var portal = target.PortalCode?.Trim();
        if (string.IsNullOrEmpty(portal) || portal.Length > 50)
            throw new ArgumentException("A portal code has 1 to 50 characters.", nameof(target));

        string path;
        if (target.UsesQueue)
        {
            var product = CheckedId(productId, nameof(productId));
            path = $"/rest/v1/content/products/{Uri.EscapeDataString(accommodation)}/{Uri.EscapeDataString(product)}/pushQueue/{Uri.EscapeDataString(portal)}";
        }
        else
        {
            path = $"/rest/v1/content/connections/{CheckedConnectionId(target.ConnectionId ?? string.Empty)}/push";
        }

        var answer = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, Address(path)), "content-push", ct);
        return new OctorateChannelPush(OctorateContentRequests.ReadProcessId(answer.Body));
    }

    public async Task<OctoratePhotoQueueEntry> UploadPhotoAsync(string accommodationId, string photoUrl, CancellationToken ct)
    {
        var accommodation = CheckedAccommodationId(accommodationId);
        if (string.IsNullOrWhiteSpace(photoUrl)
            || photoUrl.Length > MaxPhotoUrlLength
            || !Uri.TryCreate(photoUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("A photo is sent by its absolute https address.", nameof(photoUrl));
        }

        var answer = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, Address($"/rest/v1/accommodation/{Uri.EscapeDataString(accommodation)}/photos"))
            {
                Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("url", photoUrl)]),
            },
            "photo-upload",
            ct);
        return OctorateContentRequests.ReadPhotoEntry(answer.Body) ?? throw new OctorateServerException(answer.StatusCode);
    }

    public async Task DeletePhotoAsync(string accommodationId, string photoName, CancellationToken ct)
    {
        var accommodation = CheckedAccommodationId(accommodationId);
        var name = CheckedId(photoName, nameof(photoName));
        try
        {
            await SendAsync(
                () => new HttpRequestMessage(
                    HttpMethod.Delete,
                    Address($"/rest/v1/accommodation/{Uri.EscapeDataString(accommodation)}/photos/{Uri.EscapeDataString(name)}")),
                "photo-delete",
                ct);
        }
        catch (OctorateNotFoundException)
        {
        }
    }

    public async Task<OctoratePhotoQueueEntry?> GetPhotoQueueAsync(string accommodationId, string queueId, CancellationToken ct)
    {
        var accommodation = CheckedAccommodationId(accommodationId);
        var queue = CheckedId(queueId, nameof(queueId));
        OctorateAnswer answer;
        try
        {
            answer = await SendAsync(
                () => new HttpRequestMessage(
                    HttpMethod.Get,
                    Address($"/rest/v1/accommodation/{Uri.EscapeDataString(accommodation)}/queue/{Uri.EscapeDataString(queue)}")),
                "photo-queue",
                ct);
        }
        catch (OctorateNotFoundException)
        {
            return null;
        }

        return OctorateContentRequests.ReadPhotoEntry(answer.Body, queue) ?? throw new OctorateServerException(answer.StatusCode);
    }

    public async Task<OctorateContentProcess> GetContentProcessAsync(string accommodationId, string processId, CancellationToken ct)
    {
        var accommodation = CheckedAccommodationId(accommodationId);
        var process = CheckedId(processId, nameof(processId));
        var answer = await SendAsync(
            () => new HttpRequestMessage(
                HttpMethod.Get,
                Address($"/rest/v1/content/products/{Uri.EscapeDataString(accommodation)}/process/{Uri.EscapeDataString(process)}")),
            "content-process",
            ct);
        return OctorateContentRequests.ReadProcess(answer.Body);
    }

    private static StringContent JsonContent(string json) => new(json, Encoding.UTF8, "application/json");

    private Task PostContentAsync(string accommodationId, string productId, string part, string json, string operation, CancellationToken ct) =>
        SendContentAsync(HttpMethod.Post, accommodationId, productId, part, json, operation, ct);

    private Task SendContentAsync(
        HttpMethod method, string accommodationId, string productId, string part, string json, string operation, CancellationToken ct)
    {
        var accommodation = CheckedAccommodationId(accommodationId);
        var product = CheckedId(productId, nameof(productId));
        return SendAsync(
            () => new HttpRequestMessage(
                method,
                Address($"/rest/v1/content/products/{Uri.EscapeDataString(accommodation)}/{Uri.EscapeDataString(product)}/{part}"))
            {
                Content = JsonContent(json),
            },
            operation,
            ct);
    }

    private async Task<OctorateAnswer?> GetContentAsync(string accommodationId, string productId, string part, string operation, CancellationToken ct)
    {
        var accommodation = CheckedAccommodationId(accommodationId);
        var product = CheckedId(productId, nameof(productId));
        try
        {
            return await SendAsync(
                () => new HttpRequestMessage(
                    HttpMethod.Get,
                    Address($"/rest/v1/content/products/{Uri.EscapeDataString(accommodation)}/{Uri.EscapeDataString(product)}/{part}")),
                operation,
                ct);
        }
        catch (OctorateNotFoundException)
        {
            return null;
        }
    }
}
