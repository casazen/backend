using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities;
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
}
