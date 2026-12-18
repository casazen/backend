using System.Globalization;
using Casazen.Core.CheckIn.Services;

namespace Casazen.Infrastructure.Email.Templates;

public sealed record CheckinQueueAlertDetails(
    string GuestName,
    string PropertyName,
    string BookingCode,
    DateOnly Arrival,
    DateOnly Departure,
    int GuestsExpected,
    int GuestsCompleted);

public static partial class EmailTemplates
{
    public static partial class Names
    {
        public const string CheckinQueueIdentityToVerify = "checkin-queue-identity-to-verify";
        public const string CheckinQueueIncomplete = "checkin-queue-incomplete";
    }

    public static EmailContent CheckinQueueIdentityToVerify(CultureInfo culture, CheckinQueueAlertDetails details, string url)
    {
        ArgumentNullException.ThrowIfNull(details);
        var arrival = ShortDay(details.Arrival.ToDateTime(TimeOnly.MinValue), culture);
        return new EmailHtmlBuilder(culture)
            .NoticePill("CheckinQueueIdentity_Pill")
            .Title("CheckinQueueIdentity_Title", details.GuestName)
            .Paragraph("CheckinQueueIdentity_Body", details.PropertyName, arrival)
            .List(StayLines(details, culture))
            .Button("CheckinQueueIdentity_Cta", url)
            .LinkFallback("Booking_LinkFallback", url)
            .Muted("CheckinQueue_Footer")
            .Build("CheckinQueueIdentity_Subject", details.PropertyName, arrival);
    }

    public static EmailContent CheckinQueueIncomplete(CultureInfo culture, CheckinQueueAlertDetails details, string url)
    {
        ArgumentNullException.ThrowIfNull(details);
        var arrival = ShortDay(details.Arrival.ToDateTime(TimeOnly.MinValue), culture);
        return new EmailHtmlBuilder(culture)
            .NoticePill("CheckinQueueIncomplete_Pill")
            .Title("CheckinQueueIncomplete_Title", details.GuestName)
            .Paragraph("CheckinQueueIncomplete_Body", details.PropertyName, arrival, details.GuestsCompleted, details.GuestsExpected)
            .List(StayLines(details, culture))
            .Button("CheckinQueueIncomplete_Cta", url)
            .LinkFallback("Booking_LinkFallback", url)
            .Muted("CheckinQueue_Footer")
            .Build("CheckinQueueIncomplete_Subject", details.PropertyName, arrival);
    }

    // A lock screen is seen by others: the push names the house and the day, never the guest.
    public static PushText CheckinQueuePush(CultureInfo culture, string type, string propertyName, DateOnly arrival)
    {
        var title = type == CheckinQueueEvents.IdentityToVerify ? "Push_CheckinQueueIdentity_Title" : "Push_CheckinQueueIncomplete_Title";
        return new PushText(EmailTexts.Get(title, culture), $"{propertyName} · {ShortDay(arrival.ToDateTime(TimeOnly.MinValue), culture)}");
    }

    private static IEnumerable<(string Key, object?[] Args)> StayLines(CheckinQueueAlertDetails details, CultureInfo culture) =>
    [
        ("CheckinQueue_BookingLine", [details.BookingCode]),
        ("CheckinQueue_StayLine", [StayRange(details.Arrival.ToDateTime(TimeOnly.MinValue), details.Departure.ToDateTime(TimeOnly.MinValue), culture)]),
    ];
}
