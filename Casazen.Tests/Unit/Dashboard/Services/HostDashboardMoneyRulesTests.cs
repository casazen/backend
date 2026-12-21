using Casazen.Core.Bookings.Services;
using Casazen.Core.Dashboard.Services;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Web.Dashboard.DTOs;
using Xunit;

namespace Casazen.Tests.Unit.Dashboard.Services;

public class HostDashboardMoneyRulesTests
{
    private static readonly DateOnly Today = new(2026, 12, 18);
    private static readonly HostDashboardPeriod December = HostDashboardPeriod.ForMonth(new DateOnly(2026, 12, 1));

    private static HostMoneyStay Stay(string currency, DateTime checkIn, decimal total, decimal paid = 0m, bool channelCollects = false, string property = "Villa Lago TEST")
    {
        checkIn = DateTime.SpecifyKind(checkIn, DateTimeKind.Utc);
        var payments = paid > 0m
            ? new[] { new BookingMoneyPayment(PaymentStatus.Completed, paid, 0m, checkIn.AddDays(-10), true) }
            : Array.Empty<BookingMoneyPayment>();
        var facts = new BookingMoneyFacts(
            total, total, 0m, 0m, currency, channelCollects, channelCollects ? true : null, null, DateOnly.FromDateTime(checkIn), "Europe/Rome", payments);
        return new HostMoneyStay(
            Guid.NewGuid(), property, checkIn, checkIn.AddDays(2), channelCollects ? BookingSource.Airbnb : BookingSource.Manual, total,
            BookingMoney.Summarize(facts));
    }

    [Fact]
    public void Build_KeepsEachCurrencyApart_AndNeverAddsThemUp()
    {
        var euro = Stay("EUR", new DateTime(2026, 12, 5), 300m, paid: 300m);
        var franc = Stay("CHF", new DateTime(2026, 12, 10), 500m, property: "Chalet TEST");

        var money = HostDashboardMoneyRules.Build(December, Today, [euro, franc], [franc]);

        Assert.Equal(["CHF", "EUR"], money.Currencies.Select(c => c.Currency));
        var chf = money.Currencies.Single(c => c.Currency == "CHF");
        var eur = money.Currencies.Single(c => c.Currency == "EUR");
        Assert.Equal(500m, chf.Revenue);
        Assert.Equal(300m, eur.Revenue);
        Assert.Equal(500m, chf.ToCollect.Amount);
        Assert.Equal(0m, eur.ToCollect.Amount);
        Assert.Equal(["Chalet TEST"], chf.PropertyNames);
    }

    [Fact]
    public void Build_ToCollect_CountsOnlyWhatTheGuestOwes_AndSplitsTheOverdue()
    {
        var arrived = Stay("EUR", new DateTime(2026, 12, 15), 400m, paid: 100m);
        var arriving = Stay("EUR", new DateTime(2026, 12, 20), 200m);
        var channel = Stay("EUR", new DateTime(2026, 12, 19), 900m, channelCollects: true);

        var money = HostDashboardMoneyRules.Build(December, Today, [], [arrived, arriving, channel]);

        var toCollect = Assert.Single(money.Currencies).ToCollect;
        Assert.Equal(500m, toCollect.Amount);
        Assert.Equal(2, toCollect.BookingCount);
        Assert.Equal(300m, toCollect.OverdueAmount);
        Assert.Equal(1, toCollect.OverdueCount);
        Assert.Equal(Today.AddDays(-HostDashboardMoneyRules.DueLookbackDays), money.DueFrom);
        Assert.Equal(Today.AddDays(HostDashboardMoneyRules.DueAheadDays), money.DueTo);
    }

    [Fact]
    public void TodayPayment_SaysWhatTheGuestStillOwes_AndWhetherItIsOverdue()
    {
        var arrivesToday = HostTodayPayment.Of(Stay("CHF", new DateTime(2026, 12, 18), 300m, paid: 100m).Money, Today, Today);
        var leavesToday = HostTodayPayment.Of(Stay("EUR", new DateTime(2026, 12, 16), 300m, paid: 100m).Money, Today.AddDays(-2), Today);
        var paid = HostTodayPayment.Of(Stay("EUR", new DateTime(2026, 12, 16), 300m, paid: 300m).Money, Today.AddDays(-2), Today);
        var byChannel = HostTodayPayment.Of(Stay("EUR", new DateTime(2026, 12, 16), 300m, channelCollects: true).Money, Today.AddDays(-2), Today);

        Assert.Equal(new HostTodayPayment(200m, "CHF", Overdue: false), arrivesToday);
        Assert.Equal(new HostTodayPayment(200m, "EUR", Overdue: true), leavesToday);
        Assert.Equal(new HostTodayPayment(0m, "EUR", Overdue: false), paid);
        Assert.Equal(new HostTodayPayment(0m, "EUR", Overdue: false), byChannel);
    }

    [Fact]
    public void OverviewTile_SpeaksTheShownCurrency_AndStaysOutWhenItHasNone()
    {
        var franc = Stay("CHF", new DateTime(2026, 12, 20), 500m, property: "Chalet TEST");
        var pound = Stay("GBP", new DateTime(2026, 12, 21), 200m);
        var money = HostDashboardMoneyRules.Build(December, Today, [franc, pound], [franc, pound]);
        var none = HostDashboardMoneyRules.Build(December, Today, [], []);

        Assert.Equal(new HostOverviewToCollectDto(500m, "CHF", 1, 0, 0m), HostOverviewToCollectDto.Of(money, "CHF"));
        Assert.Null(HostOverviewToCollectDto.Of(money, "EUR"));
        Assert.Equal(new HostOverviewToCollectDto(0m, "EUR", 0, 0, 0m), HostOverviewToCollectDto.Of(none, "EUR"));
        var byCurrency = HostCurrencyRevenueDto.Of(money);
        Assert.Equal(["CHF", "GBP"], byCurrency.Select(c => c.Currency));
        Assert.Equal(500m, byCurrency[0].ToCollect);
        Assert.Equal(["Chalet TEST"], byCurrency[0].PropertyNames);
    }

    [Fact]
    public void OverviewTiles_CarryTheOverdueShareOfEachCurrency_WithoutMixingThem()
    {
        var francArrived = Stay("CHF", new DateTime(2026, 12, 15), 400m, paid: 100m, property: "Chalet TEST");
        var francArriving = Stay("CHF", new DateTime(2026, 12, 20), 200m, property: "Chalet TEST");
        var euroArrived = Stay("EUR", new DateTime(2026, 12, 16), 150m);

        var money = HostDashboardMoneyRules.Build(December, Today, [], [francArrived, francArriving, euroArrived]);

        Assert.Equal(new HostOverviewToCollectDto(500m, "CHF", 2, 1, 300m), HostOverviewToCollectDto.Of(money, "CHF"));
        Assert.Equal(new HostOverviewToCollectDto(150m, "EUR", 1, 1, 150m), HostOverviewToCollectDto.Of(money, "EUR"));
        var byCurrency = HostCurrencyRevenueDto.Of(money);
        var chf = byCurrency.Single(c => c.Currency == "CHF");
        var eur = byCurrency.Single(c => c.Currency == "EUR");
        Assert.Equal((500m, 2, 300m, 1), (chf.ToCollect, chf.ToCollectBookingCount, chf.ToCollectOverdue, chf.ToCollectOverdueCount));
        Assert.Equal((150m, 1, 150m, 1), (eur.ToCollect, eur.ToCollectBookingCount, eur.ToCollectOverdue, eur.ToCollectOverdueCount));
    }
}
