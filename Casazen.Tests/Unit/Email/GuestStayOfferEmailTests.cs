using System.Globalization;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.GuestPortal.Events;
using Casazen.Core.Services;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.GuestPortal;
using Xunit;

namespace Casazen.Tests.Unit.Email;

public class GuestStayOfferEmailTests
{
    private const string Link = "https://casazen.example/ospite/TEST";

    // 08:30 in July is 10:30 at the house.
    private static readonly DateTime Ends = new(2027, 7, 3, 8, 30, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("it", "450,00")]
    [InlineData("en", "450.00")]
    [InlineData("de", "450,00")]
    [InlineData("es", "450,00")]
    [InlineData("fr", "450,00")]
    public void Mail_SaysTheNewTotal_TheHourItEnds_AndWhereToAnswer(string language, string total)
    {
        var mail = EmailTemplates.GuestStayOffer(CultureInfo.GetCultureInfo(language), "Anna <b>", "Casa Limone", Terms(BookingSettlementAction.PaymentLink, 110m), "Europe/Rome", Link);

        Assert.Contains("Casa Limone", mail.Subject, StringComparison.Ordinal);
        Assert.Contains(total, mail.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("10:30", mail.HtmlBody, StringComparison.Ordinal);
        Assert.Contains(Link, mail.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("Anna <b>", mail.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("{0}", mail.HtmlBody, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(BookingSettlementAction.PaymentLink, true, false)]
    [InlineData(BookingSettlementAction.Refund, false, true)]
    [InlineData(BookingSettlementAction.None, false, false)]
    public void Mail_SpeaksOfMoney_OnlyWhenItMoves(BookingSettlementAction money, bool pays, bool getsBack)
    {
        var mail = EmailTemplates.GuestStayOffer(CultureInfo.GetCultureInfo("it"), "Anna", "Casa Limone", Terms(money, 110m), "Europe/Rome", Link);

        Assert.Equal(pays, mail.HtmlBody.Contains("link per pagare", StringComparison.Ordinal));
        Assert.Equal(getsBack, mail.HtmlBody.Contains("ti rimborsiamo", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("it")]
    [InlineData("en")]
    [InlineData("fr")]
    public void Message_InTheConversation_SaysDatesTotalAndEnd(string language)
    {
        var text = GuestStayTexts.Offer(new GuestStayOffer(Terms(BookingSettlementAction.None, 0m), Ends.AddDays(-1), GuestStayOfferState.Open), "Europe/Rome", CultureInfo.GetCultureInfo(language));

        Assert.Contains("10/07/2027", text, StringComparison.Ordinal);
        Assert.Contains("14/07/2027", text, StringComparison.Ordinal);
        Assert.Contains("450", text, StringComparison.Ordinal);
        Assert.Contains("10:30", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(StayRefusal.Taken)]
    [InlineData(StayRefusal.TooLate)]
    [InlineData(StayRefusal.Channel)]
    [InlineData(StayRefusal.Refused)]
    public void NotPossible_NamesTheDatesOfTheBooking(StayRefusal reason)
    {
        foreach (var language in new[] { "it", "en" })
        {
            var text = GuestStayTexts.NotPossible(reason, new DateOnly(2027, 7, 10), new DateOnly(2027, 7, 13), CultureInfo.GetCultureInfo(language));

            Assert.Contains("10/07/2027", text, StringComparison.Ordinal);
            Assert.Contains("13/07/2027", text, StringComparison.Ordinal);
        }
    }

    private static GuestStayOfferMadePayload Terms(BookingSettlementAction money, decimal amount) => new(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2027, 7, 10), new DateOnly(2027, 7, 13), 2, 0, new DateOnly(2027, 7, 10), new DateOnly(2027, 7, 14), 2, [],
        340m, 450m, "EUR", money, amount, Ends, "auth0|host-test");
}
