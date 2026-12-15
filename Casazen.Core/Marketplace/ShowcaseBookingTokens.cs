using Casazen.Core.Authorization;

namespace Casazen.Core.Suppliers;

/// <summary>
/// The token of the link that checks the customer's e-mail (SP-10): 32 random bytes (256 bits) as URL-safe text, shown once
/// in the e-mail, of which only the SHA-256 is stored (<c>ShowcaseBookingHold.TokenHash</c>). It is the secret of the booking:
/// whoever has it has the mailbox. It is used once (the hold is consumed by the first check) and only before the hold expires,
/// and it is compared in constant time.
/// </summary>
public static class ShowcaseBookingTokens
{
    public static string New() => LinkToken.New();

    public static string Hash(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return LinkToken.Hash(token);
    }

    /// <summary>
    /// True when <paramref name="token"/>, as it arrived (trimmed), is the one whose hash is <paramref name="storedHash"/>.
    /// Constant time; a missing, empty or over-long value never matches.
    /// </summary>
    public static bool Matches(string? storedHash, string? token) =>
        LinkToken.Matches(storedHash, token, ShowcaseBookingLimits.TokenMaxLength);
}
