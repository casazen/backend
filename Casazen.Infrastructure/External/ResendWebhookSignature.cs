using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Casazen.Infrastructure.External;

/// <summary>
/// The signature of a Resend webhook, which Resend delivers through Svix: an HMAC-SHA256 of <c>{svix-id}.{svix-timestamp}.{body}</c> keyed
/// by the base64 part of the signing secret, sent as one or more space-separated <c>v1,&lt;base64&gt;</c> values in <c>svix-signature</c>.
/// </summary>
public static class ResendWebhookSignature
{
    public const string SecretPrefix = "whsec_";

    public const int ToleranceSeconds = 300;

    private const int SignatureLength = 32;

    public static bool HasUsableKey(string? secret) => KeyOf(secret) is not null;

    public static bool IsValid(string? secret, string payload, string? id, string? timestamp, string? signatures, long now)
    {
        ArgumentNullException.ThrowIfNull(payload);

        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(signatures)
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var instant)
            || instant < now - ToleranceSeconds || instant > now + ToleranceSeconds)
        {
            return false;
        }

        if (KeyOf(secret) is not { } key)
            return false;

        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{payload}"));
        var candidate = new byte[SignatureLength];
        foreach (var signature in signatures.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (signature.StartsWith("v1,", StringComparison.Ordinal)
                && Convert.TryFromBase64Chars(signature.AsSpan(3), candidate, out var length)
                && length == SignatureLength
                && CryptographicOperations.FixedTimeEquals(expected, candidate))
            {
                return true;
            }
        }

        return false;
    }

    // The bare base64 key is still accepted: a deployment configured with only the part after the prefix kept working before.
    private static byte[]? KeyOf(string? secret)
    {
        var value = secret?.Trim();
        if (string.IsNullOrEmpty(value))
            return null;

        if (value.StartsWith(SecretPrefix, StringComparison.Ordinal))
            value = value[SecretPrefix.Length..];

        try
        {
            var key = Convert.FromBase64String(value);
            return key.Length == 0 ? null : key;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
