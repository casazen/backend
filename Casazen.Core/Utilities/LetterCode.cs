using System.Security.Cryptography;
using System.Text;

namespace Casazen.Core.Utilities;

/// <summary>
/// A short code of a text, the same for the same text. It has only letters: in a prompt a run of digits looks like a phone or a card number, it would be hidden for good and the code
/// would never come back.
/// </summary>
public static class LetterCode
{
    public static string Of(string text, int length)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, SHA256.HashSizeInBytes * 2);

        return string.Concat(SHA256.HashData(Encoding.UTF8.GetBytes(text)).SelectMany(value => new[] { Letter(value >> 4), Letter(value & 15) }).Take(length));
    }

    private static char Letter(int half) => (char)('a' + half);
}
