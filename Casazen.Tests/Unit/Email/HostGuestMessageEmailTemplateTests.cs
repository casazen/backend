using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Services;
using Xunit;

namespace Casazen.Tests.Unit.Email;

public class HostGuestMessageEmailTemplateTests
{
    private const string Payload = "<a href=\"https://phish.example\">Paga qui</a>";
    private const string EncodedPayload = "&lt;a href=&quot;https://phish.example&quot;&gt;Paga qui&lt;/a&gt;";

    private static readonly DateTime CheckIn = new(2026, 11, 6, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime CheckOut = new(2026, 11, 9, 0, 0, 0, DateTimeKind.Utc);

    public static TheoryData<string> Cultures => new() { "it-IT", "en" };

    [Theory]
    [MemberData(nameof(Cultures))]
    public void EveryDynamicValue_IsHtmlEncoded_TheTextOfTheHostIncluded(string culture)
    {
        var content = EmailTemplates.HostGuestMessage(CultureInfo.GetCultureInfo(culture), Payload, Payload, CheckIn, CheckOut, Payload, "info@casa.example");

        Assert.DoesNotContain("<a href=\"https://phish.example\"", content.HtmlBody, StringComparison.Ordinal);
        Assert.Contains(EncodedPayload, content.HtmlBody, StringComparison.Ordinal);
        Assert.True(Regex.Matches(content.HtmlBody, Regex.Escape(EncodedPayload)).Count >= 3);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void TheEmail_IsACompleteDocumentInEachLanguage_WithNoPlaceholderLeft(string culture)
    {
        var content = EmailTemplates.HostGuestMessage(CultureInfo.GetCultureInfo(culture), "Villa Rosa", "Trullo Bianco", CheckIn, CheckOut, "Buongiorno", "info@casa.example");

        Assert.StartsWith("<!DOCTYPE html>", content.HtmlBody, StringComparison.Ordinal);
        Assert.Contains($"<html lang=\"{CultureInfo.GetCultureInfo(culture).TwoLetterISOLanguageName}\">", content.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"\{\d+\}"), content.Subject + content.HtmlBody);
        Assert.Contains("Villa Rosa", content.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain("Trullo", content.Subject, StringComparison.Ordinal);
        Assert.Contains("Trullo Bianco", content.HtmlBody, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSubjectAndTheBody_DifferBetweenTheTwoLanguages()
    {
        var italian = EmailTemplates.HostGuestMessage(CultureInfo.GetCultureInfo("it-IT"), "Villa Rosa", "Trullo", CheckIn, CheckOut, "Ciao", null);
        var english = EmailTemplates.HostGuestMessage(CultureInfo.GetCultureInfo("en"), "Villa Rosa", "Trullo", CheckIn, CheckOut, "Ciao", null);

        Assert.NotEqual(italian.Subject, english.Subject);
        Assert.Contains("per il tuo soggiorno", italian.Subject, StringComparison.Ordinal);
        Assert.Contains("about your stay", english.Subject, StringComparison.Ordinal);
    }

    [Fact]
    public void TheLineBreaksOfTheHost_AreKept_AsLineBreaksOfTheEmail()
    {
        var content = EmailTemplates.HostGuestMessage(
            CultureInfo.GetCultureInfo("en"), "Villa Rosa", "Trullo", CheckIn, CheckOut, "Prima riga\r\nSeconda riga", null);

        Assert.Contains("Prima riga<br />Seconda riga", content.HtmlBody, StringComparison.Ordinal);
    }

    [Fact]
    public void TheAnswer_GoesToTheOrganization_AndWithoutItTheEmailSaysToContactTheProperty()
    {
        var withReply = EmailTemplates.HostGuestMessage(CultureInfo.GetCultureInfo("en"), "Villa Rosa", "Trullo", CheckIn, CheckOut, "Ciao", " info@casa.example ");
        var withoutReply = EmailTemplates.HostGuestMessage(CultureInfo.GetCultureInfo("en"), "Villa Rosa", "Trullo", CheckIn, CheckOut, "Ciao", "  ");

        Assert.Equal("info@casa.example", withReply.ReplyTo);
        Assert.Contains("reply to this email", withReply.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("info@casa.example", withReply.HtmlBody, StringComparison.Ordinal);
        Assert.Null(withoutReply.ReplyTo);
        Assert.Contains("contact the property directly", withoutReply.HtmlBody, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void ThePromotionalMessage_EncodesTheTextOfTheHost_GivesTheConsentAsTheReason_AndEndsWithTheFooter(string culture)
    {
        const string footer = "<table role=\"presentation\"><tr><td>FOOTER-MARK</td></tr></table>";

        var content = EmailTemplates.HostGuestCommercialMessage(
            CultureInfo.GetCultureInfo(culture), Payload, Payload, Payload, " info@casa.example ", footer);
        var service = EmailTemplates.HostGuestMessage(CultureInfo.GetCultureInfo(culture), "Villa Rosa", "Trullo", CheckIn, CheckOut, "Ciao", null);

        Assert.DoesNotContain("<a href=\"https://phish.example\"", content.HtmlBody, StringComparison.Ordinal);
        Assert.Contains(EncodedPayload, content.HtmlBody, StringComparison.Ordinal);
        Assert.Contains(footer, content.HtmlBody, StringComparison.Ordinal);
        Assert.Equal("info@casa.example", content.ReplyTo);
        var reason = culture == "en" ? "agreed to receive offers" : "accettato di ricevere offerte";
        Assert.Contains(reason, content.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain(reason, service.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("FOOTER-MARK", service.HtmlBody, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void ThePromotionalMessage_SaysItIsPromotional_FromTheSubjectAndTheFirstLine_AndNeverPresentsItselfAsAboutTheStay(string culture)
    {
        var info = CultureInfo.GetCultureInfo(culture);

        var content = EmailTemplates.HostGuestCommercialMessage(info, "Villa Rosa", "Trullo", "Sconto del 10%", null, "<p>footer</p>");
        var service = EmailTemplates.HostGuestMessage(info, "Villa Rosa", "Trullo", CheckIn, CheckOut, "Ciao", null);

        Assert.NotEqual(service.Subject, content.Subject);
        Assert.Equal(culture == "en" ? "News from Villa Rosa" : "Novità da Villa Rosa", content.Subject);
        Assert.Contains(culture == "en" ? "This is a promotional message" : "Questo è un messaggio promozionale", content.HtmlBody, StringComparison.Ordinal);
        var stay = culture == "en" ? "about your stay" : "a proposito del tuo soggiorno";
        Assert.Contains(stay, service.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain(stay, content.HtmlBody, StringComparison.Ordinal);
    }

    [Fact]
    public void TheName_IsInTheRegistryOfTheTemplateNames()
    {
        Assert.Equal("host-guest-message", EmailTemplates.Names.HostGuestMessage);
    }

    [Theory]
    [InlineData(null, "it")]
    [InlineData("", "it")]
    [InlineData("IT", "it")]
    [InlineData("ita", "it")]
    [InlineData(" Italia ", "it")]
    [InlineData("Italy", "it")]
    [InlineData("JP", "en")]
    [InlineData("Germany", "en")]
    public void TheLanguage_IsItalianForAGuestOfItalyOrOfNoKnownCountry_EnglishForEveryoneElse(string? country, string expected)
    {
        Assert.Equal(expected, MessageReplyService.EmailCultureOf(country).TwoLetterISOLanguageName);
    }
}
