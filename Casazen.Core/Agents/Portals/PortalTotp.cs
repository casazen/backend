using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace Casazen.Core.Agents.Portals;

/// <summary>The codes of an authenticator app (RFC 6238), made by the server from the key the client entrusted to it.</summary>
public sealed record PortalTotp(byte[] Key, int Digits = 6, int PeriodSeconds = 30, string Algorithm = PortalTotp.Sha1)
{
    private const string Sha1 = "SHA1";

    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private const int MinKeyBytes = 10;

    /// <summary>Reads the key as sites show it: the letters under the square code, or the whole «otpauth://» address inside it.</summary>
    public static PortalTotp? Parse(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;

        if (!text.StartsWith("otpauth:", StringComparison.OrdinalIgnoreCase))
            return Decode(text) is { } plain ? new PortalTotp(plain) : null;

        if (!Uri.TryCreate(text, UriKind.Absolute, out var address) || !address.Host.Equals("totp", StringComparison.OrdinalIgnoreCase))
            return null;

        var values = address.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .Where(pair => pair.Length == 2)
            .GroupBy(pair => pair[0].ToLowerInvariant(), pair => Uri.UnescapeDataString(pair[1]), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var digits = Number(values, "digits", 6);
        var period = Number(values, "period", 30);
        var algorithm = values.GetValueOrDefault("algorithm", Sha1).ToUpperInvariant();
        return Decode(values.GetValueOrDefault("secret")) is { } key && digits is >= 6 and <= 8 && period is >= 15 and <= 120 && algorithm is Sha1 or "SHA256" or "SHA512"
            ? new PortalTotp(key, digits, period, algorithm)
            : null;
    }

    public string At(DateTimeOffset moment)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, moment.ToUnixTimeSeconds() / PeriodSeconds);
        var hash = Algorithm switch
        {
            "SHA256" => HMACSHA256.HashData(Key, counter),
            "SHA512" => HMACSHA512.HashData(Key, counter),
            // The codes of the apps are defined on this function: the site checks them with the same one.
            _ => HMACSHA1.HashData(Key, counter),
        };
        var offset = hash[^1] & 0x0f;
        var number = BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(offset, 4)) & 0x7fffffff;
        return (number % (int)Math.Pow(10, Digits)).ToString(CultureInfo.InvariantCulture).PadLeft(Digits, '0');
    }

    /// <summary>How long the code of this moment is still good.</summary>
    public TimeSpan Left(DateTimeOffset moment) => TimeSpan.FromSeconds(PeriodSeconds - (moment.ToUnixTimeSeconds() % PeriodSeconds));

    public override string ToString() => nameof(PortalTotp);

    private static int Number(Dictionary<string, string> values, string name, int fallback) =>
        !values.TryGetValue(name, out var text) ? fallback : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

    private static byte[]? Decode(string? text)
    {
        if (text is null)
            return null;

        var bytes = new List<byte>();
        var bits = 0;
        var held = 0;
        foreach (var letter in text.Where(letter => letter is not (' ' or '-' or '=')))
        {
            var value = Alphabet.IndexOf(char.ToUpperInvariant(letter), StringComparison.Ordinal);
            if (value < 0)
                return null;
            held = (held << 5) | value;
            bits += 5;
            if (bits < 8)
                continue;
            bits -= 8;
            bytes.Add((byte)(held >> bits));
            held &= (1 << bits) - 1;
        }

        return bytes.Count >= MinKeyBytes ? [.. bytes] : null;
    }
}
