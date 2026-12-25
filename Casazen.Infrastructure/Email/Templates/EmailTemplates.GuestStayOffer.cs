using System.Globalization;
using Casazen.Core.GuestPortal.Events;
using Casazen.Core.Services;
using Casazen.Core.Utilities;

namespace Casazen.Infrastructure.Email.Templates;

public static partial class EmailTemplates
{
    public static partial class Names
    {
        public const string GuestStayOffer = "guest-stay-offer";
    }

    public static EmailContent GuestStayOffer(
        CultureInfo culture, string guestName, string propertyName, GuestStayOfferMadePayload terms, string? timeZone, string stayUrl, GuestEmailBranding? branding = null)
    {
        ArgumentNullException.ThrowIfNull(terms);
        ArgumentException.ThrowIfNullOrWhiteSpace(stayUrl);

        string Money(decimal amount) => FormatMoney((int)Math.Round(amount * 100m, MidpointRounding.AwayFromZero), terms.Currency, culture);

        var until = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(terms.ExpiresAt, DateTimeKind.Utc), RomeCalendar.ZoneOf(timeZone));
        var builder = new EmailHtmlBuilder(culture, branding)
            .Title("Guest_StayOffer_Title", guestName)
            .Paragraph("Guest_StayOffer_Dates", propertyName, terms.Arrival.ToDateTime(TimeOnly.MinValue), terms.Departure.ToDateTime(TimeOnly.MinValue),
                terms.Departure.DayNumber - terms.Arrival.DayNumber)
            .Amounts([(EmailTexts.Get("Guest_StayOffer_Before", culture), Money(terms.PreviousTotal))], "Guest_StayOffer_Total", Money(terms.NewTotal));
        if (terms.Money == BookingSettlementAction.PaymentLink)
            builder.Paragraph("Guest_StayOffer_Pay", Money(terms.MoneyAmount));
        else if (terms.Money == BookingSettlementAction.Refund)
            builder.Paragraph("Guest_StayOffer_Refund", Money(terms.MoneyAmount));

        return builder
            .Paragraph("Guest_StayOffer_Until", until.ToString(EmailTexts.Get("Format_DateTime", culture), culture))
            .Button("Guest_StayOffer_Cta", stayUrl)
            .LinkFallback("Booking_LinkFallback", stayUrl)
            .Build("Guest_StayOffer_Subject", propertyName);
    }
}
