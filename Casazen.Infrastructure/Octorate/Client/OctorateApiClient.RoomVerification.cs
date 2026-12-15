using System.Text.Json;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Octorate;

public sealed record OctorateRoomCreationResult(int? StatusCode, string? ProductId, string? ErrorType, string? Message)
{
    public string? RequestId { get; init; }
}

public sealed partial class OctorateApiClient
{
    public async Task<OctorateRoomCreationResult> CreateUnpublishedRoomForVerificationAsync(
        string accommodationId, OctorateRoomCreate room, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(room);
        var accommodation = CheckedAccommodationId(accommodationId);
        if (orgScope.PreparationAccommodationId != accommodation)
            throw OctorateAuthException.NotConnected();

        var json = OctorateContentRequests.RoomCreateBody(accommodation, room, unpublished: true);
        try
        {
            var answer = await SendAsync(
                () => new HttpRequestMessage(HttpMethod.Post, Address($"/rest/v3/roomrates/{Uri.EscapeDataString(accommodation)}")) { Content = JsonContent(json) },
                "room-create-unpublished", ct, verifyRoomCreation: true);
            return ReadRoomCreationResult(answer.StatusCode, answer.Body) with { RequestId = answer.RequestId };
        }
        catch (OctorateException error)
        {
            // A token exchange, a local refusal or a timeout is not an HTTP response to the room POST.
            return new(null, null, null, error.Code);
        }
    }

    private static readonly string[] RoomRequestFields =
    [
        "accommodationId", "adults", "bookingEngine", "breakfastIncluded", "calendar", "closeNextDays", "dormitory",
        "manualReservations", "notRefundable", "quantity", "rateName", "roomCategory", "statistic", "website",
    ];

    internal static OctorateRoomCreationResult ReadRoomCreationResult(int status, string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var nodes = RoomResponseNodes(document.RootElement).Take(100).ToArray();
            var type = nodes.Select(node => RoomErrorType(OctorateHttp.StringOf(node, "type"))).FirstOrDefault(t => t != null);
            if (status is >= 200 and < 300 && type is null && !nodes.Any(ReportsItemError))
            {
                var id = OctorateContentRequests.ReadCreatedUnitId(body);
                return new(status, id is { Length: > 0 and <= 19 } && id.All(char.IsAsciiDigit) ? id : null, null, null);
            }
            // Only fixed classifications leave this method. A field value or provider message may include credentials or personal data.
            var words = string.Join(" ", nodes.Where(n => n.ValueKind == JsonValueKind.String).Select(n => n.GetString())).ToLowerInvariant();
            var fields = RoomRequestFields.Where(field => nodes.Any(n => string.Equals(field,
                OctorateHttp.StringOf(n, "field") ?? OctorateHttp.StringOf(n, "machine_name") ?? OctorateHttp.StringOf(n, "machineName"),
                StringComparison.OrdinalIgnoreCase))).Take(5).ToArray();
            var message = fields.Length > 0 ? "Invalid room field(s): " + string.Join(", ", fields) : ClassifyRoomMessage(words);
            return new(status, null, type, message ?? (status is >= 200 and < 300 ? "Octorate reports an item error." : null));
        }
        catch (JsonException)
        {
            var message = status >= 400 && !body.TrimStart().StartsWith('<')
                ? ClassifyRoomMessage(body.ToLowerInvariant()) : null;
            return new(status, null, null, message);
        }
    }

    private static IEnumerable<JsonElement> RoomResponseNodes(JsonElement item, int depth = 0)
    {
        yield return item;
        if (depth >= 6)
            yield break;
        IEnumerable<JsonElement> children = item.ValueKind switch
        {
            JsonValueKind.Array => item.EnumerateArray(),
            JsonValueKind.Object => item.EnumerateObject().Where(p => p.Name is "data" or "errors" or "error" or "fields" or "nested"
                or "message" or "description" or "detail" or "suggestion").Select(p => p.Value),
            _ => [],
        };
        foreach (var child in children)
            foreach (var node in RoomResponseNodes(child, depth + 1))
                yield return node;
    }

    private static bool ReportsItemError(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object)
            return false;
        if (OctorateHttp.StringOf(node, "status")?.ToUpperInvariant() is "ERROR" or "FAILED" or "FAILURE" or "REJECTED")
            return true;
        if (node.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
            return true;
        return node.EnumerateObject().Any(p => p.Name is "error" or "errors" && p.Value.ValueKind switch
        {
            JsonValueKind.Array => p.Value.GetArrayLength() > 0,
            JsonValueKind.String => !string.IsNullOrWhiteSpace(p.Value.GetString()),
            JsonValueKind.Object => p.Value.EnumerateObject().Any(),
            JsonValueKind.True => true,
            _ => false,
        });
    }

    private static string? RoomErrorType(string? type) => type switch
    {
        "ApiKeyInvalid" or "ApiLoginInvalid" or "ApiParamsExemption" or "ApiPartnerServerError" or "WrongEnviroment" => type,
        { Length: >= 13 and <= 48 } when type.StartsWith("Api", StringComparison.Ordinal) && char.IsAsciiLetterUpper(type[3])
            && type.EndsWith("Exception", StringComparison.Ordinal) && type.All(char.IsAsciiLetterOrDigit) => type,
        _ => null,
    };

    private static string? ClassifyRoomMessage(string words)
    {
        if (words.Contains("read only") || words.Contains("read-only") || words.Contains("sola lettura"))
            return "Octorate reports read-only mode.";
        if ((words.Contains("room") || words.Contains("camer")) &&
            (words.Contains("limit") || words.Contains("maximum") || words.Contains("massim") || words.Contains("quota")))
            return "Octorate mentions a room limit.";
        if (words.Contains("licen"))
            return "Octorate mentions the license.";
        if (words.Contains("permission") || words.Contains("access denied") || words.Contains("not authorized") || words.Contains("autorizza"))
            return "Octorate reports an access restriction.";
        if (words.Contains("already exists") || words.Contains("duplicate"))
            return "Octorate reports an existing product.";
        var field = RoomRequestFields.FirstOrDefault(name => words.Contains(name, StringComparison.OrdinalIgnoreCase));
        return field == null ? null : "Octorate mentions the room field " + field + ".";
    }
}
