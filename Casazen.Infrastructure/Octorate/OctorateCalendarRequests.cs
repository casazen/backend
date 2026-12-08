using System.Globalization;
using System.Text;
using System.Text.Json;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Octorate;

/// <summary>
/// The body of the bulk write of the calendar and the reading of its answer, with the names of the OpenAPI (<c>CalendarBulkRequest</c>, <c>CalendarBulkValues</c>).
/// Pure: nothing here calls Octorate.
/// </summary>
internal static class OctorateCalendarRequests
{
    private const int MaxIntervalDays = 366;

    internal static string UpdateBody(IReadOnlyList<OctorateCalendarUpdate> updates)
    {
        ArgumentNullException.ThrowIfNull(updates);
        if (updates.Count == 0)
            throw new ArgumentException("A write of the calendar has at least one interval.", nameof(updates));

        if (updates.Count > OctorateApiClient.MaxCalendarUpdatesPerCall)
            throw new ArgumentException($"A write of the calendar has at most {OctorateApiClient.MaxCalendarUpdatesPerCall} intervals.", nameof(updates));

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var update in updates)
            {
                ArgumentNullException.ThrowIfNull(update);
                if (!long.TryParse(update.RoomId?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var room) || room <= 0)
                    throw new ArgumentException("The room of the calendar is a number.", nameof(updates));

                if (update.To < update.From || update.Days > MaxIntervalDays)
                    throw new ArgumentException($"An interval of the calendar is 1 to {MaxIntervalDays} days.", nameof(updates));

                if (update.Values is null || update.Values.IsEmpty)
                    throw new ArgumentException("An interval of the calendar has a value to write.", nameof(updates));

                writer.WriteStartObject();
                writer.WriteNumber("room", room);
                writer.WriteString("dateFrom", Day(update.From));
                writer.WriteString("dateTo", Day(update.To));
                writer.WritePropertyName("values");
                WriteValues(writer, update.Values);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteValues(Utf8JsonWriter writer, OctorateCalendarValues values)
    {
        writer.WriteStartObject();
        if (values.Availability is { } availability)
            writer.WriteNumber("availability", availability);

        if (values.Price is { } price)
            writer.WriteNumber("price", price);

        if (values.MinStay is { } minStay)
            writer.WriteNumber("minstay", minStay);

        if (values.MaxStay is { } maxStay)
            writer.WriteNumber("maxstay", maxStay);

        if (values.StopSells is { } stopSells)
            writer.WriteBoolean("stopSells", stopSells);

        if (values.CloseToArrival is { } closeToArrival)
            writer.WriteBoolean("closeToArrival", closeToArrival);

        if (values.CloseToDeparture is { } closeToDeparture)
            writer.WriteBoolean("closeToDeparture", closeToDeparture);

        if (values.CutOffDays is { } cutOffDays)
            writer.WriteNumber("cutOffDays", cutOffDays);

        writer.WriteEndObject();
    }

    /// <summary>
    /// The answer of the bulk call: <c>{ "success": true, "process": [ids] }</c>. An answer that says <c>success: false</c> (Octorate's way of saying it found
    /// no access to the room, or no such room) is a refusal of the request (<see cref="OctorateRequestRejectedException"/>); one that is not that object, or
    /// that does not say <c>success: true</c>, is an answer that cannot be read (<c>null</c>), never an acceptance. A <c>process</c> that is empty or absent is
    /// a result with no id: Octorate wrote nothing (a room with no license answers so). A <c>process</c> with ids <b>and</b> a non-empty <c>warnings</c> is a refusal of the request
    /// (<see cref="OctorateRequestRejectedException"/>): any warning is a chunk that was not taken whole.
    /// </summary>
    internal static OctorateCalendarUpdateResult? ReadUpdateResult(string? body, int status)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var success))
                return null;

            if (success.ValueKind == JsonValueKind.False)
                throw new OctorateRequestRejectedException(status);

            if (success.ValueKind != JsonValueKind.True)
                return null;

            var ids = new List<string>();
            if (root.TryGetProperty("process", out var process))
            {
                if (process.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in process.EnumerateArray())
                    {
                        if (OctorateJson.TextOf(item) is { } id)
                            ids.Add(id);
                    }
                }
                else if (OctorateJson.TextOf(process) is { } single)
                {
                    ids.Add(single);
                }
            }

            // Any warning of the channel manager is a chunk that was not taken whole (octorate-integration-facts.md): with no id the push says nothing was written; with ids
            // and a warning the answer is not an acceptance either, it is a refusal of the request.
            if (ids.Count > 0 && HasWarnings(root))
                throw new OctorateRequestRejectedException(status);

            return new OctorateCalendarUpdateResult(ids);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool HasWarnings(JsonElement root) =>
        root.TryGetProperty("warnings", out var warnings)
        && warnings.ValueKind switch
        {
            JsonValueKind.Array => warnings.GetArrayLength() > 0,
            JsonValueKind.String => !string.IsNullOrWhiteSpace(warnings.GetString()),
            JsonValueKind.Object => warnings.EnumerateObject().Any(),
            _ => false,
        };

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
