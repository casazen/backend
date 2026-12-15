using System.Security.Cryptography;
using Casazen.Core.Entities;
using Microsoft.AspNetCore.DataProtection;

namespace Casazen.Infrastructure.Services;

/// <summary>A reminder opens the existing checkout. Rotating its original token also revokes its reminders.</summary>
public sealed class PaymentReminderTokens(IDataProtectionProvider provider)
{
    private const string Prefix = "rem.";
    private IDataProtector For(Booking booking) =>
        provider.CreateProtector("CasaZen.PaymentReminder.v1", booking.Id.ToString("N"), booking.CheckoutTokenHash!);

    public string Create(Booking booking) => Prefix + For(booking).Protect("checkout");

    public bool Matches(Booking booking, string token)
    {
        if (string.IsNullOrEmpty(booking.CheckoutTokenHash) || token is not { Length: <= 512 }
            || !token.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        try
        {
            return For(booking).Unprotect(token[Prefix.Length..]) == "checkout";
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
