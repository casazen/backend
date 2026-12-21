using Casazen.Core.Authorization;
using Microsoft.Extensions.Configuration;

namespace Casazen.Core.Services;

/// <summary>
/// Helpers for the one-time signed link that lets a guest cancel their own booking (BK-02, BK-07, PO 2026-10-08).
/// The raw token is never stored; only its SHA-256 hash is kept on the booking
/// (<see cref="Entities.Booking.GuestCancelTokenHash"/>).
/// </summary>
public static class GuestCancellationTokens
{
    public const string TokenExpiryHoursSetting = "GuestCancellation:TokenExpiryHours";

    public const int ProvisionalTokenExpiryHours = 7 * 24;

    public static int GetTokenExpiryHours(IConfiguration configuration) =>
        Math.Max(1, configuration.GetValue(TokenExpiryHoursSetting, ProvisionalTokenExpiryHours));

    public static string NewToken() => LinkToken.New();

    public static string HashToken(string token) => LinkToken.Hash(token);

    public static bool TokenMatches(string? storedHash, string? token) => LinkToken.Matches(storedHash, token);
}
