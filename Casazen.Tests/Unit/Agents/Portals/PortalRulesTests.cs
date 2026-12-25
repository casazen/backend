using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Portals;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Agents.Services.Portals;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Portals;

public class PortalRulesTests
{
    // The key and the codes published with RFC 6238.
    private const string RfcAddress = "otpauth://totp/Prova:qualcuno?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&issuer=Prova&digits=8&period=30&algorithm=SHA1";

    [Theory]
    [InlineData(59, "94287082")]
    [InlineData(1111111109, "07081804")]
    [InlineData(1234567890, "89005924")]
    [InlineData(20000000000, "65353130")]
    public void Totp_MakesTheCodesOfTheStandard(long moment, string code) =>
        Assert.Equal(code, PortalTotp.Parse(RfcAddress)!.At(DateTimeOffset.FromUnixTimeSeconds(moment)));

    [Fact]
    public void Totp_ReadsTheKeyAsSitesWriteIt()
    {
        var moment = DateTimeOffset.FromUnixTimeSeconds(59);

        Assert.Equal("287082", PortalTotp.Parse("gezd gnbv gy3t qojq gezd gnbv gy3t qojq")!.At(moment));
        Assert.Equal(TimeSpan.FromSeconds(1), PortalTotp.Parse(RfcAddress)!.Left(moment));
        Assert.DoesNotContain("GEZD", PortalTotp.Parse(RfcAddress)!.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("123456")]
    [InlineData("GEZDGNBV")]
    [InlineData("GEZDGNBVGY3TQOJQ1890")]
    [InlineData("otpauth://hotp/Prova?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ")]
    [InlineData("otpauth://totp/Prova?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&algorithm=MD5")]
    [InlineData("https://example.com/?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ")]
    public void Totp_RefusesWhatIsNotAKey(string? text) => Assert.Null(PortalTotp.Parse(text));

    [Theory]
    [InlineData("Il tuo codice è 482913. Vale 5 minuti.", 6, "482913")]
    [InlineData("Codice di verifica: 482 913", 6, "482913")]
    [InlineData("<style>.a{width:123456px}</style><p>Your code</p><b>482913</b>", 6, "482913")]
    [InlineData("Pratica 111222 del 2026. Per entrare usa il codice 482913", 6, "482913")]
    [InlineData("Importo 482913,50 € da pagare, codice in arrivo", 6, null)]
    [InlineData("Chiama il numero 02482913 per avere il codice", 6, null)]
    [InlineData("Benvenuto 482913", 6, null)]
    [InlineData("OTP 48291", 5, "48291")]
    [InlineData("", 6, null)]
    public void Code_IsFoundOnlyNextToItsWord(string message, int digits, string? code) => Assert.Equal(code, PortalCodeText.Find(message, digits));

    [Theory]
    [InlineData(" 482-913 ", "482913")]
    [InlineData("ab12cd", "ab12cd")]
    [InlineData("12", null)]
    [InlineData("<script>", null)]
    [InlineData("123456\n7' OR 1", null)]
    [InlineData(null, null)]
    public void Code_TypedByAPerson_LosesOnlyItsSpaces(string? typed, string? code) => Assert.Equal(code, PortalCodeText.Typed(typed));

    [Theory]
    [InlineData(PortalPeriodKind.Month, "2026-12", "2026-12", "2027-01", "2027-01-16")]
    [InlineData(PortalPeriodKind.Quarter, "2026-Q4", "2026-Q4", "2027-Q1", "2027-01-16")]
    [InlineData(PortalPeriodKind.Year, "2026", "2026", "2027", "2027-01-16")]
    public void Period_KnowsTheNextOneAndItsDay(PortalPeriodKind kind, string text, string same, string next, string due)
    {
        var period = PortalPeriod.Parse(kind, text)!;

        Assert.Equal((same, next), (period.ToString(), period.Next().ToString()));
        Assert.Equal(same, period.Next().Previous().ToString());
        Assert.Equal(DateOnly.Parse(due, System.Globalization.CultureInfo.InvariantCulture), period.Due(16));
    }

    [Theory]
    [InlineData(PortalPeriodKind.Month, "2026-13")]
    [InlineData(PortalPeriodKind.Month, "2026")]
    [InlineData(PortalPeriodKind.Month, "2026-Q1")]
    [InlineData(PortalPeriodKind.Quarter, "2026-Q5")]
    [InlineData(PortalPeriodKind.Year, "2026-01")]
    [InlineData(PortalPeriodKind.Year, "1999")]
    [InlineData(PortalPeriodKind.Year, null)]
    public void Period_OfAnotherKind_IsRefused(PortalPeriodKind kind, string? text) => Assert.Null(PortalPeriod.Parse(kind, text));

    [Fact]
    public void Period_OfToday_IsTheLastOneThatIsOver()
    {
        Assert.Equal("2025-12", PortalPeriod.Last(PortalPeriodKind.Month, new DateOnly(2026, 1, 1)).ToString());
        Assert.Equal("2025-Q4", PortalPeriod.Last(PortalPeriodKind.Quarter, new DateOnly(2026, 3, 31)).ToString());
        Assert.Equal("dicembre", PortalPeriod.Last(PortalPeriodKind.Month, new DateOnly(2026, 1, 1)).Values()["period.monthName"]);
    }

    [Fact]
    public void Template_FillsNamesOnceAndNeverAnAddress()
    {
        var values = new Dictionary<string, string> { ["house.name"] = "{period} & casa/2?x=1", ["period"] = "2026-11" };

        Assert.Equal("{period} & casa/2?x=1 2026-11", PortalTemplate.Fill("{house.name} {period}", values));
        Assert.Equal("https://portale.test/?casa=%7Bperiod%7D%20%26%20casa%2F2%3Fx%3D1", PortalTemplate.FillAddress("https://portale.test/?casa={house.name}", values));
        Assert.Equal("input.amount", Assert.Throws<PortalInputMissingException>(() => PortalTemplate.Fill("{input.amount}", values)).Name);
    }

    [Theory]
    [InlineData(5, "2026-12-16")]
    [InlineData(16, "2026-12-16")]
    [InlineData(17, "2027-01-16")]
    public void Due_IsTheNextDayStillToCome(int day, string expected)
    {
        var card = new PortalCard { Operations = [new PortalOperation { Key = "a", Period = PortalPeriodKind.Month, DueDay = 16 }, new PortalOperation { Key = "b", Period = PortalPeriodKind.Month, DueDay = 1 }] };

        Assert.Equal(DateTime.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), PortalDue.Next(card, new PortalConnection { AllowedOperations = ["a"] }, new DateOnly(2026, 12, day)));
        Assert.Null(PortalDue.Next(card, new PortalConnection(), new DateOnly(2026, 12, day)));
    }

    [Theory]
    [InlineData("Portale <codici@portale.test>", true)]
    [InlineData("CODICI@PORTALE.TEST", true)]
    [InlineData("codici@posta.regione.test", true)]
    [InlineData("codici@regione.test", true)]
    [InlineData("codici@finta-regione.test", false)]
    [InlineData("regione.test@example.com", false)]
    [InlineData("codici@portale.test <altro@example.com>", false)]
    [InlineData("+39 000 000 0001", true)]
    [InlineData("MITTENTE", true)]
    [InlineData("MITTENTE2", false)]
    [InlineData(null, false)]
    public void Sender_IsOneOfThoseOfTheCard(string? sender, bool known) =>
        Assert.Equal(known, PortalCodeChannels.IsFrom(sender, ["codici@portale.test", "regione.test", "+390000000001", "Mittente"]));

    [Theory]
    [InlineData("Elimina account", false, false)]
    [InlineData("Paga ora", false, false)]
    [InlineData("Conferma", true, false)]
    [InlineData("Invia", true, false)]
    [InlineData("Elenco strutture", true, true)]
    public void Repair_NeverOffersAButtonThatSendsOrDeletes(string name, bool signingIn, bool reading)
    {
        var click = new PortalStep { Do = PortalStepAction.Click };

        Assert.Equal(signingIn, PortalPageRepair.Fits(click, new PortalOutlineItem("r1", "button", name), signingIn: true));
        Assert.Equal(reading, PortalPageRepair.Fits(click, new PortalOutlineItem("r1", "button", name), signingIn: false));
    }

    [Fact]
    public void Repair_PutsAPasswordOnlyInAFieldForPasswords()
    {
        var password = new PortalStep { Do = PortalStepAction.Fill, Secret = PortalSecret.Password };
        var userName = new PortalStep { Do = PortalStepAction.Fill, Secret = PortalSecret.UserName };

        Assert.True(PortalPageRepair.Fits(password, new PortalOutlineItem("r1", "textbox", "Parola chiave", "password"), true));
        Assert.False(PortalPageRepair.Fits(password, new PortalOutlineItem("r1", "textbox", "Password", "text"), true));
        Assert.False(PortalPageRepair.Fits(userName, new PortalOutlineItem("r1", "textbox", "Password", "password"), true));
        Assert.False(PortalPageRepair.Fits(userName, new PortalOutlineItem("r1", "button", "Nome utente"), true));
    }

    [Fact]
    public void Text_ForTheModel_HasNoPeopleInIt()
    {
        var clean = PortalPageRepair.Clean("Rossi rossi@example.com RSSMRA80A01H501U IT60X0542811101000000123456 +39 000 1234567\u200b fine", 600);

        Assert.Equal("Rossi [email] [cf] [iban] [numero]  fine", clean);
        Assert.Equal(10, PortalPageRepair.Clean(new string('a', 500), 10).Length);
        // What a reading returns keeps its numbers and its dates.
        Assert.Equal("01/11/2026 12345678 [email]", PortalPageRepair.WithoutPeople("01/11/2026 12345678 a@example.com"));
    }

    [Fact]
    public void Sms_SignatureIsTheOneOfTheProvider()
    {
        // The example of the provider's own library.
        var form = new Dictionary<string, string>
        {
            ["CallSid"] = "CA1234567890ABCDE",
            ["Digits"] = "1234",
            ["From"] = "+14158675309",
            ["To"] = "+18005551212",
            ["Caller"] = "+14158675309",
        };

        Assert.Equal("RSOYDt4T1cUTdK1PDd93/VVr8B8=", Convert.ToBase64String(TwilioPortalSmsProvider.Sign("12345", "https://mycompany.com/myapp.php?foo=1&bar=2", form)));
    }

    [Fact]
    public void Secrets_AreNeverInTheTextOfTheirRecords()
    {
        const string Secret = "non-si-deve-vedere";
        object[] records =
        [
            new PortalSecrets { UserName = Secret, Password = Secret, Totp = Secret }, new PortalWork { State = Secret, Active = Secret },
            new PortalPendingLogin(Secret, false, default, default) { Code = Secret }, new PortalAssistedSession(Secret, Secret, default),
            new Core.Agents.Contracts.PortalConnectionDraft { UserName = Secret, Password = Secret, TotpKey = Secret }, new Core.Agents.Contracts.SpidConsentDraft(null, true, null, Secret, Secret),
            new PortalBrowserAction(PortalBrowserActions.Fill) { Value = Secret }, new PortalBrowserReply(true) { State = Secret, Text = Secret },
            new Casazen.Web.Agents.DTOs.AgentPortalInputDto { Username = Secret, Password = Secret, OtpSecret = Secret }, new Casazen.Web.Agents.DTOs.AgentPortalCodeDto(Secret),
            new Casazen.Web.Agents.DTOs.AgentSpidConsentDto(null, true, null, Secret, Secret), new Casazen.Web.Agents.DTOs.AgentAssistedInputDto { Value = Secret },
            new PortalMail([Secret], Secret, Secret, default, true), new PortalSms(Secret, Secret, Secret),
        ];

        Assert.All(records, record => Assert.DoesNotContain(Secret, record.ToString()!, StringComparison.Ordinal));
    }

    [Fact]
    public void Reasons_ThatFollowARefusal_AreNeverTriedAgain()
    {
        foreach (var code in new[] { PortalReasons.PasswordRejected, PortalReasons.CodeRejected, PortalReasons.AccountLocked, PortalReasons.Captcha, PortalReasons.SiteRefused, PortalReasons.SubmitUncertain, PortalReasons.SubmitRejected, PortalReasons.PageChanged })
            Assert.False(PortalReasons.IsTransient(code), code);
    }

    [Fact]
    public void Consent_IsNeededForWhatOnlyThePersonHolds()
    {
        Assert.Null(PortalConsent.VersionFor(PortalAccessKind.Password));
        Assert.Null(PortalConsent.VersionFor(PortalAccessKind.Assisted));
        Assert.All(new[] { PortalAccessKind.OtpApp, PortalAccessKind.OtpEmail, PortalAccessKind.OtpSms }, kind => Assert.Equal(PortalConsent.CodesVersion, PortalConsent.VersionFor(kind)));
        Assert.Equal(PortalConsent.SpidVersion, PortalConsent.VersionFor(PortalAccessKind.SpidAutomatic));
    }
}
