using System.Globalization;

namespace Casazen.Infrastructure.Email.Templates;

public static partial class EmailTemplates
{
    public static partial class Names
    {
        public const string GuestExtraApproved = "guest-extra-approved";
        public const string GuestCharge = "guest-charge";
        public const string GuestExtraPaymentReminder = "guest-extra-payment-reminder";
        public const string GuestExtraDeclined = "guest-extra-declined";
        public const string GuestExtraLapsed = "guest-extra-lapsed";
        public const string GuestExtraConfirmed = "guest-extra-confirmed";
        public const string GuestExtraWithdrawn = "guest-extra-withdrawn";
        public const string GuestExtraNotConfirmed = "guest-extra-not-confirmed";
    }

    public static EmailContent GuestExtraApproved(CultureInfo culture, string guestName, string extraName, int amountCents,
        string? currency, DateTime dueAtUtc, string servicesUrl, GuestEmailBranding? branding = null, GuestExtraPaymentDetails? details = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(servicesUrl);
        var builder = new EmailHtmlBuilder(culture, branding);
        var due = builder.FormatInstant(dueAtUtc);
        return PaymentRequest(builder, details, guestName, extraName, amountCents, currency, servicesUrl,
                details?.HostName is { Length: > 0 } host ? ("Guest_ExtraApproved_Pill", host) : null,
                ("Guest_ExtraApproved_Title", "Guest_ExtraApproved_Body", due))
            .Build("Guest_ExtraApproved_Subject", extraName);
    }

    public static EmailContent GuestCharge(CultureInfo culture, string guestName, string chargeName, int amountCents,
        string? currency, string servicesUrl, GuestEmailBranding? branding = null, GuestExtraPaymentDetails? details = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(servicesUrl);
        return PaymentRequest(new EmailHtmlBuilder(culture, branding), details, guestName, chargeName, amountCents, currency, servicesUrl, null,
                ("Guest_Charge_Title", "Guest_Charge_Body", string.Empty))
            .Build("Guest_Charge_Subject", chargeName);
    }

    public static EmailContent GuestExtraPaymentReminder(CultureInfo culture, string guestName, string extraName, int amountCents,
        string? currency, DateTime dueAtUtc, string servicesUrl, GuestEmailBranding? branding = null, GuestExtraPaymentDetails? details = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(servicesUrl);
        var builder = new EmailHtmlBuilder(culture, branding);
        var due = builder.FormatInstant(dueAtUtc);
        return PaymentRequest(builder, details, guestName, extraName, amountCents, currency, servicesUrl, null,
                ("Guest_ExtraReminder_Title", "Guest_ExtraReminder_Body", due))
            .Build("Guest_ExtraReminder_Subject", extraName, due);
    }

    private static EmailHtmlBuilder PaymentRequest(EmailHtmlBuilder builder, GuestExtraPaymentDetails? details, string guestName,
        string extraName, int amountCents, string? currency, string servicesUrl, (string Key, string Host)? pill,
        (string Title, string Body, string Due) text)
    {
        var culture = builder.Culture;
        var total = FormatMoney(amountCents, currency, culture);
        var quantity = details?.Quantity ?? 1;
        builder.Photo(details?.PhotoUrl, details?.PropertyName);
        if (pill is { } approvedBy)
            builder.Pill(approvedBy.Key, approvedBy.Host);
        builder
            .Title(text.Title, guestName, extraName)
            .Paragraph(text.Body, extraName, text.Due)
            .Amounts([(quantity > 1 ? $"{extraName} × {quantity.ToString(culture)}" : extraName, total)], "Guest_Extra_Total", total)
            .PayButton("Guest_Extra_PayAmountCta", servicesUrl, total)
            .Muted("Guest_Extra_PaymentNote")
            .Panel("Guest_Extra_PortalPanel", "Guest_Extra_PortalLink", servicesUrl)
            .LinkFallback("Booking_LinkFallback", servicesUrl);
        if (details is { BookingCode.Length: > 0, PropertyName.Length: > 0 })
            builder.Muted("Guest_Extra_FooterBooking", details.BookingCode, details.PropertyName);
        if (details is { RemindersLeft: > 0 })
            builder.Muted(details.RemindersLeft >= 2 ? "Guest_Extra_FooterReminders" : "Guest_Extra_FooterLastReminder");
        return builder;
    }

    public static EmailContent GuestExtraDeclined(CultureInfo culture, string guestName, string extraName, string servicesUrl,
        GuestEmailBranding? branding = null, Core.GuestPortal.GuestExtraDeclineReason? reason = null, string? hostMessage = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(servicesUrl);
        var builder = new EmailHtmlBuilder(culture, branding)
            .Heading("Guest_ExtraDeclined_Heading")
            .Paragraph("Guest_Extra_Greeting", guestName)
            .Paragraph("Guest_ExtraDeclined_Body", extraName);
        if (reason is Core.GuestPortal.GuestExtraDeclineReason.Date)
            builder.Paragraph("Guest_ExtraDeclined_ReasonDate");
        else if (reason is Core.GuestPortal.GuestExtraDeclineReason.NotReady)
            builder.Paragraph("Guest_ExtraDeclined_ReasonNotReady");
        return builder
            .Quote("Guest_ExtraDeclined_MessageLabel", hostMessage)
            .Button("Guest_Extra_OtherExtrasCta", servicesUrl)
            .Build("Guest_ExtraDeclined_Subject", extraName);
    }

    public static EmailContent GuestExtraWithdrawn(CultureInfo culture, string guestName, string extraName, string servicesUrl,
        GuestEmailBranding? branding = null) =>
        Notice(culture, branding, "Guest_ExtraWithdrawn", guestName, extraName, servicesUrl, "Guest_StayLinkCta");

    public static EmailContent GuestExtraNotConfirmed(CultureInfo culture, string guestName, string extraName, string servicesUrl,
        GuestEmailBranding? branding = null) =>
        Notice(culture, branding, "Guest_ExtraNotConfirmed", guestName, extraName, servicesUrl, "Guest_Extra_OtherExtrasCta");

    private static EmailContent Notice(CultureInfo culture, GuestEmailBranding? branding, string key, string guestName, string extraName,
        string servicesUrl, string ctaKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(servicesUrl);
        return new EmailHtmlBuilder(culture, branding)
            .Heading(key + "_Heading")
            .Paragraph("Guest_Extra_Greeting", guestName)
            .Paragraph(key + "_Body", extraName)
            .Button(ctaKey, servicesUrl)
            .Build(key + "_Subject", extraName);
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

public sealed record GuestExtraPaymentDetails(string? PhotoUrl, string? HostName, int Quantity, string? BookingCode, string? PropertyName, int RemindersLeft);
