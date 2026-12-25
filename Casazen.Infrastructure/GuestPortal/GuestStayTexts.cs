using System.Globalization;
using System.Resources;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Email.Templates;

namespace Casazen.Infrastructure.GuestPortal;

public enum StayRefusal
{
    Taken,
    TooLate,
    Channel,
    Refused,
}

/// <summary>What CasaZen writes by itself to a guest about other dates: GuestStayTexts.resx (Italian) and .en.resx (English, for every other language), with the same keys.</summary>
public static class GuestStayTexts
{
    public const string ResourceName = "Casazen.Infrastructure.GuestPortal.GuestStayTexts";

    public static ResourceManager Resources { get; } = new(ResourceName, typeof(GuestStayTexts).Assembly);

    public static string Offer(GuestStayOffer offer, string? timeZone, CultureInfo guest)
    {
        ArgumentNullException.ThrowIfNull(offer);

        var culture = Written(guest);
        var terms = offer.Terms;
        var until = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(terms.ExpiresAt, DateTimeKind.Utc), RomeCalendar.ZoneOf(timeZone));
        return Format("Offer", culture, Day(terms.Arrival), Day(terms.Departure), terms.Departure.DayNumber - terms.Arrival.DayNumber,
            Money(terms.NewTotal, terms.Currency, culture), Money(terms.PreviousTotal, terms.Currency, culture), until.ToString("HH:mm", CultureInfo.InvariantCulture), Day(DateOnly.FromDateTime(until)));
    }

    public static string NotPossible(StayRefusal reason, DateOnly arrival, DateOnly departure, CultureInfo guest) => Format($"NotPossible{reason}", Written(guest), Day(arrival), Day(departure));

    private static CultureInfo Written(CultureInfo guest)
    {
        ArgumentNullException.ThrowIfNull(guest);
        return CultureInfo.GetCultureInfo(guest.TwoLetterISOLanguageName == "it" ? "it-IT" : "en-GB");
    }

    private static string Day(DateOnly date) => date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    private static string Money(decimal amount, string currency, CultureInfo culture) =>
        EmailTemplates.FormatMoney((int)Math.Round(amount * 100m, MidpointRounding.AwayFromZero), currency, culture);

    private static string Format(string key, CultureInfo culture, params object[] values) =>
        string.Format(culture, Resources.GetString(key, culture) ?? throw new MissingManifestResourceException($"The text '{key}' is missing from {ResourceName}."), values);
}
