using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Services;

public sealed class WhatsAppWebhookProcessor(WhatsAppChatService chat)
{
    public async Task<IReadOnlyList<Guid>> ProcessAsync(ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var media = new List<Guid>();
        JsonDocument json;
        try { json = JsonDocument.Parse(body); }
        catch (JsonException) { return media; }
        using (json)
        {
            if (Value(json.RootElement, "object") != "whatsapp_business_account") return media;
            foreach (var entry in Items(json.RootElement, "entry"))
                foreach (var change in Items(entry, "changes"))
                {
                    var value = Field(change, "value");
                    var numberId = Value(Field(value, "metadata"), "phone_number_id");
                    if (numberId is null) continue;
                    var field = Value(change, "field");
                    if (field == "history")
                    {
                        await ReceiveHistoryAsync(numberId, value, media, ct);
                        continue;
                    }
                    if (field is not ("messages" or "smb_message_echoes")) continue;
                    var echo = field == "smb_message_echoes";
                    foreach (var msg in Items(value, echo ? "message_echoes" : "messages"))
                    {
                        var recipient = Recipient(Value(msg, echo ? "to" : "from"));
                        if (recipient is null || Value(msg, "id") is not { Length: > 0 } id || Timestamp(msg) is not { } time) continue;
                        var contact = Items(value, "contacts").FirstOrDefault(c => Recipient(Value(c, "wa_id")) == recipient);
                        Add(media, await chat.ReceiveAsync(numberId, recipient, Value(Field(contact, "profile"), "name"), id, MessageText(msg),
                            time, echo ? OtaMessageDirection.Outbound : OtaMessageDirection.Inbound, echo ? OtaMessageDeliveryState.Sent : null, ct,
                            media: MediaOf(msg)));
                    }
                    foreach (var status in Items(value, "statuses"))
                    {
                        var delivery = Value(status, "status") switch
                        {
                            "sent" or "delivered" or "read" => OtaMessageDeliveryState.Sent,
                            "failed" => OtaMessageDeliveryState.Error,
                            _ => (OtaMessageDeliveryState?)null,
                        };
                        if (delivery is null) continue;
                        if (Value(status, "biz_opaque_callback_data") is { } callback && callback.StartsWith("cz:", StringComparison.Ordinal)
                            && Guid.TryParse(callback[3..], out var messageId))
                            await chat.UpdateDeliveryAsync(numberId, messageId, delivery.Value, true, ct, Value(status, "id"));
                        else if (Recipient(Value(status, "recipient_id")) is { } to && Value(status, "id") is { Length: > 0 } id
                            && Timestamp(status) is { } time)
                            await chat.ReceiveAsync(numberId, to, null, id, string.Empty, time, OtaMessageDirection.Outbound, delivery, ct);
                    }
                }
        }
        return media;
    }

    private async Task ReceiveHistoryAsync(string numberId, JsonElement value, List<Guid> media, CancellationToken ct)
    {
        foreach (var chunk in Items(value, "history"))
            foreach (var thread in Items(chunk, "threads"))
            {
                if (Recipient(Value(thread, "id")) is not { } contact) continue;
                foreach (var msg in Items(thread, "messages"))
                {
                    if (Value(msg, "id") is not { Length: > 0 } id || Timestamp(msg) is not { } time) continue;
                    var inbound = Recipient(Value(msg, "from")) == contact;
                    if (!inbound && Recipient(Value(msg, "to")) != contact) continue;
                    var status = Value(Field(msg, "history_context"), "status")?.ToLowerInvariant();
                    Add(media, await chat.ReceiveAsync(numberId, contact, null, id, MessageText(msg), time,
                        inbound ? OtaMessageDirection.Inbound : OtaMessageDirection.Outbound,
                        inbound ? null : status == "failed" ? OtaMessageDeliveryState.Error : OtaMessageDeliveryState.Sent,
                        ct, alreadyRead: inbound && status == "read", media: MediaOf(msg)));
                }
            }
    }

    private static void Add(List<Guid> media, Guid? id)
    {
        if (id is { } value) media.Add(value);
    }

    internal static WhatsAppMedia? MediaOf(JsonElement msg)
    {
        if (WhatsAppMediaRules.KindOf(Value(msg, "type")) is not { } kind) return null;
        var content = Field(msg, kind);
        return Value(content, "id") is { Length: > 0 and <= 128 } id
            ? new WhatsAppMedia(id, kind, Value(content, "mime_type"), Value(content, "filename"))
            : null;
    }

    private static string? Recipient(string? value)
    {
        var digits = value?.TrimStart('+');
        return digits is { Length: >= 5 and <= 20 } && digits.All(char.IsAsciiDigit) ? digits : null;
    }

    private static DateTime? Timestamp(JsonElement msg)
    {
        var timestamp = Field(msg, "timestamp");
        if (timestamp.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) return null;
        return long.TryParse(timestamp.ToString(), out var seconds) && seconds is > 0 and <= 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : null;
    }

    // A file's caption is its text; a file without one has no text and is shown by itself.
    internal static string MessageText(JsonElement msg)
    {
        var type = Value(msg, "type") ?? "unknown";
        var content = Field(msg, type);
        if (WhatsAppMediaRules.KindOf(type) is not null && Value(content, "id") is { Length: > 0 })
            return Value(content, "caption") ?? string.Empty;
        return Value(content, "body") ?? Value(content, "caption") ?? Value(content, "text") ?? Value(content, "emoji")
            ?? Value(Field(content, "button_reply"), "title") ?? Value(Field(content, "list_reply"), "title")
            ?? Value(content, "filename") ?? $"[{type}]";
    }

    private static JsonElement Field(JsonElement obj, string field) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(field, out var value) ? value : default;
    private static string? Value(JsonElement obj, string field) =>
        Field(obj, field) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static IEnumerable<JsonElement> Items(JsonElement obj, string field) =>
        Field(obj, field) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray() : [];
}
