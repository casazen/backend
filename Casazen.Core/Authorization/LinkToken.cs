using System.Security.Cryptography;
using System.Text;

namespace Casazen.Core.Authorization;

/// <summary>Shared wire format for opaque links. Expiry and single-use rules belong to each workflow.</summary>
internal static class LinkToken
{
    internal static string New() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    internal static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    internal static bool Matches(string? storedHash, string? token, int maxLength = 128)
    {
        if (string.IsNullOrEmpty(storedHash) || string.IsNullOrWhiteSpace(token) || token.Length > maxLength)
            return false;

        var actual = Encoding.ASCII.GetBytes(Hash(token.Trim()));
        var expected = Encoding.ASCII.GetBytes(storedHash);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
