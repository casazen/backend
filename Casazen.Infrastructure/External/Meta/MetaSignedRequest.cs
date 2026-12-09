using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Casazen.Infrastructure.External.Meta;

// The signed_request Meta posts to the deauthorize and data deletion callbacks: "<signature>.<payload>", both base64url. The HMAC is computed over
// the payload as it was sent (the encoded string), not over the decoded JSON.
public static class MetaSignedRequest
{
    public static string? UserIdOf(string? signedRequest, string appSecret, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(signedRequest) || signedRequest.Length > 8192 || string.IsNullOrWhiteSpace(appSecret)) return null;
        var parts = signedRequest.Trim().Split('.');
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0) return null;

        byte[] signature;
        byte[] payload;
        try
        {
            signature = WebEncoders.Base64UrlDecode(parts[0]);
            payload = WebEncoders.Base64UrlDecode(parts[1]);
        }
        catch (FormatException)
        {
            return null;
        }

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret.Trim()), Encoding.ASCII.GetBytes(parts[1]));
        if (signature.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(signature, expected)) return null;

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("algorithm", out var algorithm) || algorithm.ValueKind != JsonValueKind.String ||
                !string.Equals(algorithm.GetString(), "HMAC-SHA256", StringComparison.OrdinalIgnoreCase))
                return null;
            if (root.TryGetProperty("issued_at", out var issued) && issued.ValueKind == JsonValueKind.Number && issued.TryGetInt64(out var seconds) &&
                DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime > now.AddMinutes(10))
                return null;
            if (!root.TryGetProperty("user_id", out var user)) return null;
            var id = user.ValueKind is JsonValueKind.String or JsonValueKind.Number ? user.ToString() : null;
            return id is { Length: > 0 and <= 64 } && id.All(char.IsAsciiDigit) ? id : null;
        }
        catch (Exception e) when (e is JsonException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
