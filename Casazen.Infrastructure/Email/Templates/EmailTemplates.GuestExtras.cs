using System.Globalization;

namespace Casazen.Infrastructure.Email.Templates;

public static partial class EmailTemplates
{
    public static partial class Names
    {
        public const string GuestExtraApproved = "guest-extra-approved";
        public const string GuestExtraPaymentReminder = "guest-extra-payment-reminder";
        public const string GuestExtraDeclined = "guest-extra-declined";
        public const string GuestExtraLapsed = "guest-extra-lapsed";
        public const string GuestExtraConfirmed = "guest-extra-confirmed";
    }

    public static EmailContent GuestExtraApproved(CultureInfo culture, string guestName, string extraName, int amountCents,
        string? currency, DateTime dueAtUtc, string servicesUrl, GuestEmailBranding? branding = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(servicesUrl);
        var builder = new EmailHtmlBuilder(culture, branding);
        return builder
            .Heading("Guest_ExtraApproved_Heading", extraName)
            .Paragraph("Guest_Extra_Greeting", guestName)
            .Paragraph("Guest_ExtraApproved_Body", extraName, builder.FormatInstant(dueAtUtc))
            .Paragraph("Guest_Extra_Amount", FormatMoney(amountCents, currency, culture))
            .Button("Guest_Extra_PayCta", servicesUrl)
            .LinkFallback("Booking_LinkFallback", servicesUrl)
            .Muted("Guest_Extra_PaymentNote")
            .Build("Guest_ExtraApproved_Subject", extraName);
    }

    public static EmailContent GuestExtraPaymentReminder(CultureInfo culture, string guestName, string extraName, int amountCents,
        string? currency, DateTime dueAtUtc, string servicesUrl, GuestEmailBranding? branding = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(servicesUrl);
        var builder = new EmailHtmlBuilder(culture, branding);
        var due = builder.FormatInstant(dueAtUtc);
        return builder
            .Heading("Guest_ExtraReminder_Heading")
            .Paragraph("Guest_Extra_Greeting", guestName)
            .Paragraph("Guest_ExtraReminder_Body", extraName, due)
            .Paragraph("Guest_Extra_Amount", FormatMoney(amountCents, currency, culture))
            .Button("Guest_Extra_PayCta", servicesUrl)
            .LinkFallback("Booking_LinkFallback", servicesUrl)
            .Muted("Guest_Extra_PaymentNote")
            .Build("Guest_ExtraReminder_Subject", extraName, due);
    }

    public static EmailContent GuestExtraDeclined(CultureInfo culture, string guestName, string extraName, string servicesUrl,
        GuestEmailBranding? branding = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(servicesUrl);
        return new EmailHtmlBuilder(culture, branding)
            .Heading("Guest_ExtraDeclined_Heading")
            .Paragraph("Guest_Extra_Greeting", guestName)
            .Paragraph("Guest_ExtraDeclined_Body", extraName)
            .Button("Guest_Extra_OtherExtrasCta", servicesUrl)
            .Build("Guest_ExtraDeclined_Subject", extraName);
    }

    public static EmailContent GuestExtraLapsed(CultureInfo culture, string guestName, string extraName, string servicesUrl,
        GuestEmailBranding? branding = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(servicesUrl);
        return new EmailHtmlBuilder(culture, branding)
            .Heading("Guest_ExtraLapsed_Heading")
            .Paragraph("Guest_Extra_Greeting", guestName)
            .Paragraph("Guest_ExtraLapsed_Body", extraName)
            .Button("Guest_Extra_OtherExtrasCta", servicesUrl)
            .Build("Guest_ExtraLapsed_Subject", extraName);
    }

    public static EmailContent GuestExtraConfirmed(CultureInfo culture, string guestName, string extraName, int amountCents,
        string? currency, string servicesUrl, GuestEmailBranding? branding = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(servicesUrl);
        return new EmailHtmlBuilder(culture, branding)
            .Heading("Guest_ExtraConfirmed_Heading")
            .Paragraph("Guest_Extra_Greeting", guestName)
            .Paragraph("Guest_ExtraConfirmed_Body", extraName, FormatMoney(amountCents, currency, culture))
            .Button("Guest_StayLinkCta", servicesUrl)
            .Build("Guest_ExtraConfirmed_Subject", extraName);
    }
}
