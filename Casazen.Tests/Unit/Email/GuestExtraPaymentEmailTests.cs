using System.Globalization;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Xunit;

namespace Casazen.Tests.Unit.Email;

public class GuestExtraPaymentEmailTests
{
    private const string Url = "https://app.casazen.test/s/AbCdEfGhIjKlMnOpQrStUv?page=extras";
    private static readonly DateTime Due = new(2026, 12, 19, 11, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void GuestExtraApproved_WithDetails_ShowsPlaceHostAmountAndReminders()
    {
        var details = new GuestExtraPaymentDetails("https://cdn.example.com/villa.jpg", "Villa Glicine", 2, "ABCDE-FGHIJ", "Villa Glicine", 2);

        var email = EmailTemplates.GuestExtraApproved(CultureInfo.GetCultureInfo("it-IT"), "Sophie", "Colazione", 2800, "EUR", Due, Url, null, details);

        Assert.Contains("<img src=\"https://cdn.example.com/villa.jpg\"", email.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("Approvato da Villa Glicine", email.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("Ciao Sophie, «Colazione» ti aspetta", email.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("Colazione × 2", email.HtmlBody, StringComparison.Ordinal);
        Assert.Matches(@"Paga 28,00\s€ e conferma", email.HtmlBody);
        Assert.Contains("prenotazione ABCDE-FGHIJ a Villa Glicine", email.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("24 ore prima e 2 ore prima", email.HtmlBody, StringComparison.Ordinal);
    }

    [Fact]
    public void GuestExtraPaymentReminder_LastReminderAndUnsafeValues_OmitsWhatCannotBeShownAndEncodesTheRest()
    {
        var details = new GuestExtraPaymentDetails("http://cdn.example.com/villa.jpg", "<b>Host</b>", 1, null, null, 0);

        var email = EmailTemplates.GuestExtraPaymentReminder(CultureInfo.GetCultureInfo("en"), "<script>", "Late check-out", 3000, "EUR", Due, Url, null, details);

        Assert.DoesNotContain("<img", email.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("Approved by", email.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", email.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("We will remind you", email.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("You receive this e-mail for booking", email.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("Open the portal", email.HtmlBody, StringComparison.Ordinal);
    }
}
