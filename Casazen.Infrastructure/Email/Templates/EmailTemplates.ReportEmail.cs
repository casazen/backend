using System.Globalization;

namespace Casazen.Infrastructure.Email.Templates;

public static partial class EmailTemplates
{
    public static EmailContent ReportEmail(CultureInfo culture, string orgName, string period, string? reportsUrl)
    {
        var builder = new EmailHtmlBuilder(culture)
            .Paragraph("ReportEmail_Greeting")
            .Paragraph("ReportEmail_Body", orgName, period);
        if (!string.IsNullOrWhiteSpace(reportsUrl))
            builder = builder.Button("ReportEmail_Cta", reportsUrl).LinkFallback("Booking_LinkFallback", reportsUrl);
        return builder
            .Muted("ReportEmail_TurnOff")
            .Build("ReportEmail_Subject", orgName, period);
    }
}
