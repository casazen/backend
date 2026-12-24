using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Xunit;

namespace Casazen.Tests.Unit.Bookings.Services;

public class BookingMoneyTests
{
    private static BookingMoneyFacts Facts(bool channel = false, bool? collects = null, decimal? commission = null, params BookingMoneyPayment[] payments) =>
        new(1240m, 1050m, 80m, 30m, "EUR", channel, collects, commission, new DateOnly(2026, 12, 22), "Europe/Rome", payments);

    [Fact]
    public void Summarize_DirectWithPartialPayment_GuestOwesTheRest()
    {
        var money = BookingMoney.Summarize(Facts(payments:
            new BookingMoneyPayment(PaymentStatus.Completed, 400m, 0m, new DateTime(2026, 12, 1, 23, 30, 0, DateTimeKind.Utc), true)));

        Assert.Equal(400m, money.Collected);
        Assert.Equal(840m, money.ToCollect);
        Assert.Equal(840m, money.ToCollectFromGuest);
        Assert.Equal(0m, money.ToCollectFromChannel);
        Assert.Equal(BookingMoneyCollector.Host, money.Collector);
        Assert.Null(money.ChannelCommission);
        Assert.Equal(BookingPayoutSource.Stripe, money.ExpectedPayout!.Source);
        Assert.Equal(new DateOnly(2026, 12, 2), money.ExpectedPayout.ExpectedOn);
        Assert.Equal([BookingMoneyLineKind.Stay, BookingMoneyLineKind.Cleaning, BookingMoneyLineKind.TouristTax, BookingMoneyLineKind.Extra],
            money.Lines.Select(l => l.Kind));
        Assert.Equal(80m, money.Lines.Single(l => l.Kind == BookingMoneyLineKind.Extra).Amount);
    }

    [Fact]
    public void Summarize_ChannelCollects_PayoutIsTotalLessCommissionTheDayAfterArrival()
    {
        var money = BookingMoney.Summarize(Facts(channel: true, collects: true, commission: 186m));

        Assert.Equal(BookingMoneyCollector.Channel, money.Collector);
        Assert.Equal(1240m, money.ToCollectFromChannel);
        Assert.Equal(0m, money.ToCollectFromGuest);
        Assert.Equal(1054m, money.ExpectedPayout!.Amount);
        Assert.Equal(new DateOnly(2026, 12, 23), money.ExpectedPayout.ExpectedOn);
        Assert.All(money.Lines, l => Assert.Equal(BookingMoneyPayer.Channel, l.Payer));
    }

    [Fact]
    public void Summarize_ChannelUnknownCollector_NoPayoutUntilMoneyArrives()
    {
        var money = BookingMoney.Summarize(Facts(channel: true));

        Assert.Equal(BookingMoneyCollector.Unknown, money.Collector);
        Assert.Null(money.ExpectedPayout);
    }

    [Fact]
    public void Summarize_RefundsAndFailedPayments_NotCollected()
    {
        var money = BookingMoney.Summarize(Facts(payments:
        [
            new BookingMoneyPayment(PaymentStatus.PartiallyRefunded, 500m, 100m, null, false),
            new BookingMoneyPayment(PaymentStatus.Failed, 300m, 0m, null, true),
        ]));

        Assert.Equal(400m, money.Collected);
        Assert.Equal(BookingPayoutSource.Host, money.ExpectedPayout!.Source);
        Assert.Null(money.ExpectedPayout.ExpectedOn);
    }

    private static Booking DirectBooking(BookingStatus status = BookingStatus.Confirmed) => new()
    {
        Status = status,
        TotalPrice = 350m,
        BasePrice = 300m,
        CleaningFee = 50m,
        CheckInDate = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc),
        Property = new Property { Timezone = "Europe/Rome" },
    };

    [Fact]
    public void ToCollectFromGuest_DirectWithPartialPayment_IsTheRest()
    {
        var toCollect = BookingMoney.ToCollectFromGuest(DirectBooking(),
            [new BookingPaymentFact(PaymentStatus.Completed, 100m, 0m), new BookingPaymentFact(PaymentStatus.Canceled, 200m, 0m)]);

        Assert.Equal(250m, toCollect);
    }

    [Fact]
    public void ToCollectFromGuest_CancelledBooking_IsZero()
    {
        Assert.Equal(0m, BookingMoney.ToCollectFromGuest(DirectBooking(BookingStatus.Cancelled), []));
    }

    [Fact]
    public void ToCollectFromGuest_ChannelCollects_IsZero()
    {
        var booking = DirectBooking();
        booking.Source = BookingSource.BookingCom;
        booking.OctorateReservationId = "TEST-1";
        booking.OtaCompanyCollect = true;

        Assert.Equal(0m, BookingMoney.ToCollectFromGuest(booking, []));
    }

    // Three nights at 290 with a 90 cleaning fee collected by the portal; the host collects the tourist tax and the late check-out.
    private static BookingMoneyFacts PortalStay(bool taxPaid = false) =>
        new(960m, 870m, 90m, 0m, "EUR", true, true, 144m, new DateOnly(2026, 12, 22), "Europe/Rome", [])
        {
            Nights = 3,
            Tax = new BookingMoneyTax(TouristTaxCollector.Host, 15m, 0m, taxPaid, null, 2, 1, 3, 2.5m),
            Charges = [new BookingMoneyCharge(Guid.NewGuid(), "Late check-out", 30m, false, true, AddedByHost: true)],
        };

    [Fact]
    public void Summarize_PortalStayWithTaxAndCharge_SplitsWhoPaysWhat()
    {
        var money = BookingMoney.Summarize(PortalStay());

        Assert.Equal((1005m, 960m, 45m), (money.Total, money.ChannelShare, money.GuestShare));
        Assert.Equal((30m, 15m, 960m), (money.Collected, money.ToCollectFromGuest, money.ToCollectFromChannel));
        Assert.Equal((15m, 816m), (money.ChannelCommissionPercent, money.ExpectedPayout!.Amount));
        Assert.Null(money.ChannelPaymentFee);
        Assert.Equal(money.Total, money.Lines.Sum(l => l.Amount));
        Assert.Equal((3, 290m), (money.Lines[0].Nights, money.Lines[0].PricePerNight));
        Assert.Equal([BookingMoneyPayer.Channel, BookingMoneyPayer.Channel, BookingMoneyPayer.Guest, BookingMoneyPayer.Guest], money.Lines.Select(l => l.Payer));
        Assert.Equal([null, null, false, true], money.Lines.Select(l => l.Settled));
    }

    [Fact]
    public void Summarize_TaxPaidAtTheProperty_LeavesNothingToTheGuest()
    {
        var money = BookingMoney.Summarize(PortalStay(taxPaid: true));

        Assert.Equal((45m, 0m, 960m), (money.Collected, money.ToCollectFromGuest, money.ToCollectFromChannel));
    }

    // The stay is worth 243,30 and the tax 18: whichever way the tax reaches CasaZen, what came in never reads as more than what was owed.
    [Theory]
    [InlineData(243.30, 261.30, false, 261.30, 18, 261.30)]
    [InlineData(261.30, 261.30, false, 279.30, 0, 279.30)]
    [InlineData(261.30, 261.30, false, 279.30, 18, 279.30)]
    [InlineData(261.30, 261.30, false, 261.30, 18, 279.30)]
    [InlineData(261.30, 261.30, true, 279.30, 0, 279.30)]
    public void Summarize_TaxPaidWithTheStay_IsCountedOnceAndStaysInTheTotal(
        double stay, double total, bool portal, double paid, double taxCollected, double expected)
    {
        var facts = new BookingMoneyFacts(
            (decimal)total, (decimal)stay, 0m, 18m, "EUR", portal, portal ? true : null, null, new DateOnly(2026, 12, 26), "Europe/Rome",
            [new BookingMoneyPayment(PaymentStatus.Completed, (decimal)paid, 0m, null, false)])
        {
            Tax = new BookingMoneyTax(portal ? TouristTaxCollector.Channel : TouristTaxCollector.Host, 18m, (decimal)taxCollected, false, null, 2, 0, 3, 3m),
        };

        var money = BookingMoney.Summarize(facts);

        Assert.Equal(((decimal)expected, (decimal)expected, 0m), (money.Total, money.Collected, money.ToCollect));
        Assert.Equal(money.Total, money.Lines.Sum(l => l.Amount));
        Assert.Equal(18m, Assert.Single(money.Lines, l => l.Kind == BookingMoneyLineKind.TouristTax).Amount);
    }

    [Fact]
    public void Summarize_ChannelGivesTheNet_TheRestIsItsPaymentFee()
    {
        var money = BookingMoney.Summarize(PortalStay() with { ChannelNet = 802.56m });

        Assert.Equal((13.44m, 802.56m), (money.ChannelPaymentFee, money.ExpectedPayout!.Amount));
    }

    [Fact]
    public void Summarize_CardPayments_SayWhatStripeKept_OnlyForThePaymentsItAlreadyTold()
    {
        var at = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var facts = new BookingMoneyFacts(600m, 600m, 0m, 0m, "EUR", false, null, null, new DateOnly(2026, 12, 22), "Europe/Rome",
        [
            new BookingMoneyPayment(PaymentStatus.PartiallyRefunded, 400m, 50m, at, true) { ProviderFee = 5.85m },
            new BookingMoneyPayment(PaymentStatus.Completed, 100m, 0m, at, true),
            new BookingMoneyPayment(PaymentStatus.Completed, 100m, 0m, at, false),
        ]);

        Assert.Equal(new BookingCardCost(400m, 5.85m, 344.15m), BookingMoney.Summarize(facts).CardCost);
        Assert.Null(BookingMoney.Summarize(facts with { Payments = [] }).CardCost);
    }

    [Fact]
    public void Summarize_ExtraPaidWithTheBooking_IsNotCountedTwice()
    {
        var facts = new BookingMoneyFacts(400m, 300m, 50m, 0m, "EUR", false, null, null, new DateOnly(2026, 12, 22), "Europe/Rome", [])
        {
            Charges = [new BookingMoneyCharge(Guid.NewGuid(), "Colazione", 50m, true, true)],
        };

        var money = BookingMoney.Summarize(facts);

        Assert.Equal(400m, money.Total);
        Assert.Equal(400m, money.Lines.Sum(l => l.Amount));
        Assert.Equal("Colazione", Assert.Single(money.Lines, l => l.Kind == BookingMoneyLineKind.Extra).Charge!.Name);
    }

    [Fact]
    public void Summarize_NightsAtDifferentPrices_ShowsNoSinglePrice()
    {
        var facts = PortalStay() with { Stay = 871m, Total = 961m };

        Assert.Null(BookingMoney.Summarize(facts).Lines[0].PricePerNight);
    }

    [Fact]
    public void FactsOf_BasePriceIncludesTheCleaning_LinesAddUpToTheTotal()
    {
        var booking = DirectBooking();
        booking.TotalPrice = 300m;

        var money = BookingMoney.Summarize(BookingMoney.FactsOf(booking));

        Assert.Equal([250m, 50m], money.Lines.Select(l => l.Amount));
        Assert.Equal(300m, money.Total);
    }

    [Fact]
    public void RatePerNight_DifferentRates_IsUnknown()
    {
        Assert.Equal(2.5m, BookingMoney.RatePerNight([(7.5m, 3), (7.5m, 3)]));
        Assert.Null(BookingMoney.RatePerNight([(7.5m, 3), (3m, 3)]));
    }
}
