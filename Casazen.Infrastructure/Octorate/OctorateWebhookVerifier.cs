using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Events;
using Casazen.Core.Utilities;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Octorate;

/// <summary>
/// Authenticates a call to the Octorate webhook (ADR-023-R7, OCT-08, S24): CasaZen puts a secret in the address it registers
/// (<c>/api/webhooks/octorate/{secret}</c>) and compares it, in constant time, with <c>Octorate:WebhookSecret</c>. Octorate also signs each
/// delivery: its <c>hmac</c> is the HMAC-SHA1, in hex, of the <c>content</c> text, keyed with the webhook key Octorate support issues to the
/// application (<c>Octorate:WebhookHmacKey</c>), which <see cref="CheckSignature"/> verifies.
/// </summary>
/// <remarks>
/// The body is never trusted: the handlers re-read the object through the API before any effect. A configured secret that is empty,
/// shorter than <see cref="MinSecretLength"/> or a committed placeholder is a configuration error the controller answers with 500,
/// never an accepted call.
/// </remarks>
public sealed class OctorateWebhookVerifier(IConfiguration configuration)
{
    public const string SecretKey = "Octorate:WebhookSecret";

    public const string HmacKeyKey = "Octorate:WebhookHmacKey";

    public const int MinHmacKeyLength = 16;

    private const string HmacKeyPrefix = "whsec_";

    private const int MaxSignatureLength = 128;

    public const int MinSecretLength = 32;

    private const int MaxPresentedLength = 512;

    public string? ConfiguredSecret => configuration[SecretKey]?.Trim() is { Length: > 0 } secret ? secret : null;

    public bool HasUsableSecret => ConfiguredSecret is { Length: >= MinSecretLength };

    public bool IsValid(string? presented)
    {
        var configured = ConfiguredSecret;
        if (configured is null || configured.Length < MinSecretLength
            || string.IsNullOrEmpty(presented) || presented.Length > MaxPresentedLength)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)),
            SHA256.HashData(Encoding.UTF8.GetBytes(configured)));
    }

    public bool HasHmacKey => HmacKeys().Count > 0;

    public OctorateWebhookSignatureCheck CheckSignature(string? body, string? contentType)
    {
        var keys = HmacKeys();
        if (keys.Count == 0)
            return new OctorateWebhookSignatureCheck(OctorateWebhookSignature.NoKey);

        if (!TryReadSignedContent(body, contentType, out var content, out var signature))
            return new OctorateWebhookSignatureCheck(OctorateWebhookSignature.Missing);

        if (content is null || signature.Length > MaxSignatureLength || !TryHex(signature, out var presented))
            return new OctorateWebhookSignatureCheck(OctorateWebhookSignature.Invalid);

        // The OpenAPI names HMAC-SHA1; a 32-byte signature is read as HMAC-SHA256, in case the sandbox and the documentation differ.
        var (algorithm, sign) = presented.Length switch
        {
            20 => ("sha1", (Func<byte[], byte[], byte[]>)HMACSHA1.HashData),
            32 => ("sha256", HMACSHA256.HashData),
            _ => (null, null),
        };
        if (sign is null)
            return new OctorateWebhookSignatureCheck(OctorateWebhookSignature.Invalid);

        var signed = Encoding.UTF8.GetBytes(content);
        foreach (var (form, key) in keys)
        {
            if (CryptographicOperations.FixedTimeEquals(sign(key, signed), presented))
                return new OctorateWebhookSignatureCheck(OctorateWebhookSignature.Valid, $"{algorithm}/{form}");
        }

        return new OctorateWebhookSignatureCheck(OctorateWebhookSignature.Invalid);
    }

    // The key Octorate issued starts with "whsec_" and nothing says whether the prefix is part of it, nor whether the rest is text or base64:
    // each reading is tried, and the one that matched is logged so the others can be dropped once a real delivery has shown it.
    private List<(string Form, byte[] Key)> HmacKeys()
    {
        var keys = new List<(string, byte[])>();
        var configured = configuration[HmacKeyKey]?.Trim();
        if (ConfigurationPlaceholder.IsMissing(configured) || configured!.Length < MinHmacKeyLength)
            return keys;

        keys.Add(("key", Encoding.UTF8.GetBytes(configured)));
        if (!configured.StartsWith(HmacKeyPrefix, StringComparison.Ordinal))
            return keys;

        var rest = configured[HmacKeyPrefix.Length..];
        keys.Add(("key-without-prefix", Encoding.UTF8.GetBytes(rest)));

        var decoded = new byte[rest.Length];
        if (Convert.TryFromBase64String(rest, decoded, out var written) && written > 0)
            keys.Add(("key-base64", decoded[..written]));

        return keys;
    }

    private static bool TryReadSignedContent(string? body, string? contentType, out string? content, out string signature)
    {
        content = null;
        signature = string.Empty;
        if (string.IsNullOrWhiteSpace(body)
            || contentType?.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            string? hmac = null;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name.Equals("hmac", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                    hmac ??= property.Value.GetString();
                else if (property.Name.Equals("content", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                    content ??= property.Value.GetString();
            }

            if (string.IsNullOrWhiteSpace(hmac))
                return false;

            signature = hmac.Trim();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryHex(string text, out byte[] bytes)
    {
        bytes = [];
        if (text.Length == 0 || text.Length % 2 != 0)
            return false;

        try
        {
            bytes = Convert.FromHexString(text);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

public enum OctorateWebhookSignature
{
    NoKey,
    Missing,
    Invalid,
    Valid,
}

/// <param name="Match">How the signature matched (<c>sha1/key</c>, <c>sha1/key-without-prefix</c>, ...), never the key; <c>null</c> unless valid.</param>
public sealed record OctorateWebhookSignatureCheck(OctorateWebhookSignature Outcome, string? Match = null);

/// <summary>
/// The routing keys of an Octorate notification, and nothing else of its body (ADR-022-R21): the event name, the accommodation code and
/// the object id, or the room when the accommodation is not named. A delivery is an envelope (<c>type</c>, <c>reference</c>, <c>subscription</c>)
/// with its object as JSON text in <c>content</c> (OpenAPI, createSubscription); the sandbox delivered <c>{"ping": "&lt;string&gt;"}</c>. The keys
/// are looked for, without regard to case, in the body (JSON or form), then in <c>content</c>, in a <c>data</c> object and in a <c>ping</c> that
/// is itself a JSON object; the event name may also come from the <c>event</c> query parameter of the registered address. A key that is missing
/// or not a plain identifier is <c>null</c>: such a notification is acknowledged and recorded nowhere, and the reconciliation reads the change.
/// </summary>
/// <param name="EventName">An Octorate event name of <see cref="OctorateWebhookEvents"/>, or <c>null</c>.</param>
/// <param name="AccommodationId">The accommodation id, or <c>null</c>.</param>
/// <param name="ObjectId">The reservation, thread or content id, or <c>null</c>.</param>
/// <param name="ProductId">The Octorate room, read when the accommodation is not named, or <c>null</c>.</param>
public sealed record OctorateWebhookNotification(string? EventName, string? AccommodationId, string? ObjectId, string? ProductId = null)
{
    private static readonly string[] EventKeys = ["event", "eventType", "eventName", "webhookType", "type"];
    private static readonly string[] AccommodationKeys = ["accommodationId", "accommodation", "idAccommodation", "structureId", "propertyId"];

    // The "reference" of a delivery is the Octorate id of its object; the "refer" of a reservation is the code of the channel, so it comes last.
    private static readonly string[] ObjectKeys = ["objectId", "reservationId", "threadId", "contentId", "reservation", "reference", "refer"];

    // A content notification names the room (octorateProduct) and not the accommodation.
    private static readonly string[] ProductKeys = ["octorateProduct", "productId", "product"];

    private static readonly string[] NestedTextKeys = ["content", "ping"];

    private static readonly Regex Identifier = new("^[A-Za-z0-9_.:-]{1,64}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static OctorateWebhookNotification Read(string? body, string? contentType, string? eventOfTheAddress)
    {
        var fields = IsForm(contentType) ? FormFields(body) : JsonFields(body);
        var eventName = OctorateWebhookEvents.Normalize(First(fields, EventKeys)) ?? OctorateWebhookEvents.Normalize(eventOfTheAddress);
        return new OctorateWebhookNotification(
            eventName,
            IdentifierOrNull(First(fields, AccommodationKeys)),
            IdentifierOrNull(First(fields, ObjectKeys)),
            IdentifierOrNull(First(fields, ProductKeys)));
    }

    private static bool IsForm(string? contentType) =>
        contentType?.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true;

    private static string? First(IReadOnlyDictionary<string, string> fields, string[] keys)
    {
        foreach (var key in keys)
        {
            if (fields.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return null;
    }

    private static string? IdentifierOrNull(string? value) => value is not null && Identifier.IsMatch(value) ? value : null;

    private static Dictionary<string, string> FormFields(string? body)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(body))
            return fields;

        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0)
                continue;

            var key = Uri.UnescapeDataString(pair[..separator].Replace('+', ' '));
            var value = Uri.UnescapeDataString(pair[(separator + 1)..].Replace('+', ' '));
            fields.TryAdd(key, value);
        }

        return fields;
    }

    private static Dictionary<string, string> JsonFields(string? body)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(body))
            return fields;

        try
        {
            using var document = JsonDocument.Parse(body);
            Collect(document.RootElement, fields, depth: 0);
        }
        catch (JsonException)
        {
        }

        return fields;
    }

    private static void Collect(JsonElement element, Dictionary<string, string> fields, int depth)
    {
        if (element.ValueKind != JsonValueKind.Object || depth > 2)
            return;

        // Octorate delivers its object as JSON text in "content", with the accommodation inside it (OpenAPI, createSubscription). What is nested is
        // read after the envelope, so a "type" or an "id" of the object never takes the place of the envelope's.
        var nested = new List<Action>();
        foreach (var property in element.EnumerateObject())
        {
            switch (property.Value.ValueKind)
            {
                case JsonValueKind.String:
                    var text = property.Value.GetString();
                    if (NestedTextKeys.Contains(property.Name, StringComparer.OrdinalIgnoreCase)
                        && text is not null
                        && text.TrimStart().StartsWith('{'))
                    {
                        nested.Add(() => CollectNested(text, fields, depth + 1));
                    }
                    else if (text is not null)
                        fields.TryAdd(property.Name, text);
                    break;
                case JsonValueKind.Number:
                    fields.TryAdd(property.Name, property.Value.GetRawText());
                    break;
                case JsonValueKind.Object when property.Name.Equals("data", StringComparison.OrdinalIgnoreCase)
                                               || property.Name.Equals("ping", StringComparison.OrdinalIgnoreCase):
                    var value = property.Value;
                    nested.Add(() => Collect(value, fields, depth + 1));
                    break;
                case JsonValueKind.Object when AccommodationKeys.Contains(property.Name, StringComparer.OrdinalIgnoreCase):
                    if (OctorateHttp.StringOf(property.Value, "id") is { } id)
                        fields.TryAdd(property.Name, id);
                    break;
            }
        }

        foreach (var collect in nested)
            collect();
    }

    private static void CollectNested(string json, Dictionary<string, string> fields, int depth)
    {
        try
        {
            using var nested = JsonDocument.Parse(json);
            Collect(nested.RootElement, fields, depth);
        }
        catch (JsonException)
        {
        }
    }
}
