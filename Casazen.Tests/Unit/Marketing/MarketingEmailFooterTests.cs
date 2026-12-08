using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Marketing;
using Casazen.Infrastructure.Marketing;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class MarketingEmailFooterTests
{
    private const string Unsubscribe = "https://app.casazen.test/unsubscribe?t=a&o=b";

    private static readonly CultureInfo Italian = CultureInfo.GetCultureInfo("it-IT");

    private static OrgEntity FullOrg() => new()
    {
        Name = "rossi-host",
        DisplayName = "Casa Rossi",
        LegalName = "Rossi Ospitalità S.r.l.",
        RegisteredOffice = "Via Roma 1, 00100 Roma",
        HasPartitaIva = true,
        PartitaIvaNumber = "IT01234567890",
        ContactEmail = "info@rossi-host.it",
        ContactEmailPublic = true,
        PublicPhone = "+390612345678",
        ContactPhone = "+393331112222",
        FiscalCode = "RSSMRA80A01H501U",
    };

    private static string Footer(OrgEntity org, CultureInfo? culture = null) =>
        MarketingEmailFooter.Html(CampaignSenderIdentity.Of(org).Sender, Unsubscribe, culture ?? Italian);

    [Fact]
    public void Html_FullOperator_NamesTheSenderTheOfficeTheVatAndThePublishedContacts()
    {
        var html = Footer(FullOrg());

        Assert.Contains("Comunicazione commerciale di Rossi Ospitalità S.r.l. (Casa Rossi)", html, StringComparison.Ordinal);
        Assert.Contains("Via Roma 1, 00100 Roma · P. IVA IT01234567890", html, StringComparison.Ordinal);
        Assert.Contains("href=\"mailto:info@rossi-host.it\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"tel:+390612345678\"", html, StringComparison.Ordinal);
        Assert.Contains($"href=\"{Unsubscribe.Replace("&", "&amp;", StringComparison.Ordinal)}\"", html, StringComparison.Ordinal);
        Assert.Contains(">Annulla iscrizione</a> | <a", html, StringComparison.Ordinal);
        Assert.Contains(">Unsubscribe</a>", html, StringComparison.Ordinal);
        Assert.True(CampaignSenderIdentity.Of(FullOrg()).Sender.IsComplete);
    }

    [Fact]
    public void Html_NeverPrintsWhatTheHostDidNotPublish()
    {
        var org = FullOrg();
        org.ContactEmailPublic = false;
        org.PublicPhone = null;
        org.HasPartitaIva = false;

        var html = Footer(org);

        Assert.DoesNotContain("info@rossi-host.it", html, StringComparison.Ordinal);
        Assert.DoesNotContain("3331112222", html, StringComparison.Ordinal);
        Assert.DoesNotContain("RSSMRA80A01H501U", html, StringComparison.Ordinal);
        Assert.DoesNotContain("IT01234567890", html, StringComparison.Ordinal);
        Assert.Contains("Per scriverci rispondi a questa e-mail.", html, StringComparison.Ordinal);
        Assert.Equal("info@rossi-host.it", CampaignSenderIdentity.Of(org).ReplyTo);
    }

    [Fact]
    public void Html_WithoutLegalData_FallsBackToTheNameOfTheAccount_AndTheSenderIsIncomplete()
    {
        var identity = CampaignSenderIdentity.Of(new OrgEntity { Name = "host-42", DisplayName = "  ", ContactEmail = "not an address" });

        var html = MarketingEmailFooter.Html(identity.Sender, Unsubscribe, Italian);

        Assert.Contains("Comunicazione commerciale di host-42", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Per scriverci", html, StringComparison.Ordinal);
        Assert.Equal("host-42", identity.FromName);
        Assert.Null(identity.ReplyTo);
        Assert.False(identity.Sender.IsComplete);
        Assert.False(identity.Sender.HasContact);
    }

    [Fact]
    public void Html_HostileValues_AreEncoded_AndBidiControlsAreRemoved()
    {
        var org = FullOrg();
        org.LegalName = "<script>alert(1)</script> S.r.l.‮evil";
        org.RegisteredOffice = "Via \"Roma\"\r\n1";

        var html = Footer(org);

        Assert.DoesNotContain("<script>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("‮", html, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", html, StringComparison.Ordinal);
        Assert.Contains("Via &quot;Roma&quot; 1", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("de-DE", "it", "Abmelden")]
    [InlineData("", "en", "Unsubscribe")]
    [InlineData(null, "fr", "Se désabonner")]
    [InlineData("xx", "es", "Darse de baja")]
    public void CultureFor_TheLanguageOfTheContact_ElseTheOneOfTheAccount(string? contact, string org, string optOut)
    {
        var culture = MarketingEmailFooter.CultureFor(contact, org);

        var html = Footer(FullOrg(), culture);

        Assert.Contains($">{optOut}</a>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Html_InEnglish_HasASingleOptOutLink()
    {
        var html = Footer(FullOrg(), CultureInfo.GetCultureInfo("en"));

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "Unsubscribe</a>"));
        Assert.Contains("Commercial communication from Rossi Ospitalità S.r.l. (Casa Rossi)", html, StringComparison.Ordinal);
    }
}
