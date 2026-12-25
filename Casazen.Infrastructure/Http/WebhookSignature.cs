using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Casazen.Infrastructure.Http;

/// <summary>
/// The «Standard Webhooks» signature (the one of Svix and Resend): an HMAC-SHA256 of <c>{id}.{timestamp}.{body}</c>, keyed by the base64 part of the secret and written as one or
/// more space-separated <c>v1,&lt;base64&gt;</c> values.
/// </summary>
public static class WebhookSignature
{
    public const string SecretPrefix = "whsec_";
    public const string IdHeader = "webhook-id";
    public const string TimestampHeader = "webhook-timestamp";
    public const string SignatureHeader = "webhook-signature";
    public const int ToleranceSeconds = 300;

    private const int SecretBytes = 32;
    private const int SignatureLength = 32;
    private const string Version = "v1,";

    public static string NewSecret() => SecretPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(SecretBytes));

    public static bool HasUsableKey(string? secret) => KeyOf(secret) is not null;

    public static string Sign(string secret, string id, long timestamp, ReadOnlySpan<byte> body)
    {
        var key = KeyOf(secret) ?? throw new ArgumentException("The secret holds no usable key.", nameof(secret));
        return Version + Convert.ToBase64String(HashOf(key, id, timestamp.ToString(CultureInfo.InvariantCulture), body));
    }

    public static bool IsValid(string? secret, ReadOnlySpan<byte> body, string? id, string? timestamp, string? signatures, long now)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(signatures)
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var instant)
            || instant < now - ToleranceSeconds || instant > now + ToleranceSeconds)
        {
            return false;
        }

        if (KeyOf(secret) is not { } key)
            return false;

        var expected = HashOf(key, id, timestamp, body);
        var candidate = new byte[SignatureLength];
        foreach (var signature in signatures.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (signature.StartsWith(Version, StringComparison.Ordinal)
                && Convert.TryFromBase64Chars(signature.AsSpan(Version.Length), candidate, out var length)
                && length == SignatureLength
                && CryptographicOperations.FixedTimeEquals(expected, candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static byte[] HashOf(byte[] key, string id, string timestamp, ReadOnlySpan<byte> body)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hash.AppendData(Encoding.UTF8.GetBytes($"{id}.{timestamp}."));
        hash.AppendData(body);
        return hash.GetHashAndReset();
    }

    // The bare base64 key is accepted too: a deployment configured with only the part after the prefix kept working before.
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
