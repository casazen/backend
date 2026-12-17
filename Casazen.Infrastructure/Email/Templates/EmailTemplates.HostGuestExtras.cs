using System.Globalization;

namespace Casazen.Infrastructure.Email.Templates;

public sealed record HostGuestExtraDetails(
    string GuestName,
    string ExtraName,
    int Quantity,
    int AmountCents,
    string? Currency,
    string PropertyName,
    string BookingCode,
    DateTime CheckIn,
    DateTime CheckOut,
    int Guests,
    DateTime? ServiceStartsAtUtc,
    string? GuestNote,
    string? StandardTime = null);

public enum HostGuestExtraOutcome { Paid, Lapsed, Expired }

public static partial class EmailTemplates
{
    public static partial class Names
    {
        public const string HostGuestExtraRequest = "host-guest-extra-request";
        public const string HostGuestExtraOutcome = "host-guest-extra-outcome";
    }

    public static EmailContent HostGuestExtraRequest(CultureInfo culture, HostGuestExtraDetails details, bool reminder,
        string approveUrl, string declineUrl)
    {
        ArgumentNullException.ThrowIfNull(details);
        var builder = new EmailHtmlBuilder(culture);
        var total = FormatMoney(details.AmountCents, details.Currency, culture);
        var day = details.ServiceStartsAtUtc is { } at ? ShortDay(Local(at), culture) : ShortDay(details.CheckIn, culture);
        var when = details.ServiceStartsAtUtc is { } start
            ? string.Format(culture, EmailTexts.Get("Host_GuestExtra_WhenValue", culture), day, Local(start).ToString("HH:mm", CultureInfo.InvariantCulture))
            : day;
        if (details.StandardTime is { Length: > 0 } standard)
            when += string.Format(culture, EmailTexts.Get("Host_GuestExtra_InsteadOf", culture), standard);
        var extra = details.Quantity > 1 ? $"{details.ExtraName} × {details.Quantity.ToString(culture)}" : details.ExtraName;
        var stay = string.Format(culture, EmailTexts.Get("Host_GuestExtra_StayValue", culture), details.BookingCode,
            StayRange(details.CheckIn, details.CheckOut, culture), details.Guests);
        var firstName = details.GuestName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? details.GuestName;

        return builder
            .NoticePill(reminder ? "Host_GuestExtraReminder_Pill" : "Host_GuestExtra_Pill")
            .Title("Host_GuestExtra_Title", firstName, extra)
            .Paragraph(reminder ? "Host_GuestExtraReminder_Body" : "Host_GuestExtra_Body", details.GuestName)
            .Amounts(
                [
                    (EmailTexts.Get("Host_GuestExtra_Booking", culture), stay),
                    (EmailTexts.Get("Host_GuestExtra_Property", culture), details.PropertyName),
                    (EmailTexts.Get("Host_GuestExtra_When", culture), when),
                ],
                "Host_GuestExtra_Price",
                total)
            .GuestWords(details.GuestNote)
            .ChoiceButtons("Host_GuestExtra_Approve", approveUrl, "Host_GuestExtra_Decline", declineUrl)
            .Muted("Host_GuestExtra_How")
            .LinkFallback("Booking_LinkFallback", approveUrl)
            .Muted("Host_GuestExtra_Footer", details.PropertyName)
            .Build(reminder ? "Host_GuestExtraReminder_Subject" : "Host_GuestExtra_Subject", details.ExtraName, details.PropertyName, day);
    }

    public static EmailContent HostGuestExtraOutcome(CultureInfo culture, HostGuestExtraDetails details, HostGuestExtraOutcome outcome, string requestsUrl)
    {
        ArgumentNullException.ThrowIfNull(details);
        var key = outcome switch
        {
            Templates.HostGuestExtraOutcome.Paid => "Host_GuestExtraPaid",
            Templates.HostGuestExtraOutcome.Lapsed => "Host_GuestExtraLapsed",
            _ => "Host_GuestExtraExpired",
        };
        var total = FormatMoney(details.AmountCents, details.Currency, culture);
        return new EmailHtmlBuilder(culture)
            .Heading(key + "_Heading")
            .Paragraph(key + "_Body", details.ExtraName, details.PropertyName, details.GuestName, total)
            .Button("Host_GuestExtra_OpenCta", requestsUrl)
            .LinkFallback("Booking_LinkFallback", requestsUrl)
            .Muted("Host_GuestExtra_Footer", details.PropertyName)
            .Build(key + "_Subject", details.ExtraName, details.PropertyName);
    }

    // A lock screen is seen by others: the push names the extra, the house, the day and the price, never the guest.
    public static PushText HostGuestExtraPush(CultureInfo culture, string type, string extraName, string propertyName, DateTime? serviceStartsAtUtc, int amountCents, string? currency)
    {
        var builder = new EmailHtmlBuilder(culture);
        var total = FormatMoney(amountCents, currency, culture);
        var title = type switch
        {
            Core.Services.PushTypes.GuestExtraReminder => "Push_GuestExtraReminder_Title",
            Core.Services.PushTypes.GuestExtraPaid => "Push_GuestExtraPaid_Title",
            Core.Services.PushTypes.GuestExtraLapsed => "Push_GuestExtraLapsed_Title",
            Core.Services.PushTypes.GuestExtraExpired => "Push_GuestExtraExpired_Title",
            _ => "Push_GuestExtraRequest_Title",
        };
        var day = serviceStartsAtUtc is { } at ? ShortDay(Local(at), culture) : null;
        var parts = new[] { extraName, propertyName, day, total }.Where(p => !string.IsNullOrWhiteSpace(p));
        return new PushText(EmailTexts.Get(title, culture), string.Join(" · ", parts));
    }

    private static DateTime Local(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Core.Utilities.RomeCalendar.TimeZone);

    private static string ShortDay(DateTime day, CultureInfo culture) => day.ToString("ddd d MMM", culture).Replace(".", "", StringComparison.Ordinal);

    private static string StayRange(DateTime from, DateTime to, CultureInfo culture) =>
        from.Month == to.Month && from.Year == to.Year
            ? $"{from.Day.ToString(culture)}–{to.ToString("d MMM", culture).Replace(".", "", StringComparison.Ordinal)}"
            : $"{from.ToString("d MMM", culture).Replace(".", "", StringComparison.Ordinal)} – {to.ToString("d MMM", culture).Replace(".", "", StringComparison.Ordinal)}";
}
