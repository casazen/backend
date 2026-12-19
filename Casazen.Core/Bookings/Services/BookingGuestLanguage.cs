using Casazen.Core.Utilities;

namespace Casazen.Core.Bookings.Services;

public enum GuestLanguageSource
{
    CheckIn,
    Country,
}

public sealed record BookingGuestLanguage(string Language, GuestLanguageSource Source)
{
    public static BookingGuestLanguage? Of(string? checkInLanguage, string? country)
    {
        if (GuestLanguages.Normalize(checkInLanguage) is { } chosen)
            return new BookingGuestLanguage(chosen, GuestLanguageSource.CheckIn);

        return GuestLanguages.OfCountry(country) is { } byCountry
            ? new BookingGuestLanguage(byCountry, GuestLanguageSource.Country)
            : null;
    }
}
