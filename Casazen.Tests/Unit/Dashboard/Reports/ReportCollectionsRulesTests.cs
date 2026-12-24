using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Xunit;

namespace Casazen.Tests.Unit.Dashboard.Reports;

public class ReportCollectionsRulesTests
{
    private static readonly DateOnly Today = new(2026, 12, 18);

    private static ReportCashIn Cash(int dayAfterCheckOut, decimal amount, PaymentMethod method = PaymentMethod.CreditCard, BookingSource source = BookingSource.Direct) =>
        new(new DateOnly(2026, 6, 10).AddDays(dayAfterCheckOut), new DateOnly(2026, 6, 10), amount, method, source);

    private static ReportBalance Balance(DateOnly checkOut, decimal amount, string guest) => new(
        Guid.NewGuid(), "TEST01", guest, Guid.NewGuid(), "Torretta", BookingSource.Direct, checkOut.AddDays(-3), checkOut,
        ReportCollectionsRules.DaysOverdue(checkOut, Today), amount, ReportBalanceAction.Remind, null);

    // Paid ten days before leaving counts zero, then 3 and 12 days late: (0 + 3 + 12) / 3 = 5. A fully refunded payment was never kept.
    [Fact]
    public void FiguresOf_EarlyLateAndRefunded_AveragesTheDaysFromDeparture()
    {
        var figures = ReportCollectionsRules.FiguresOf(
            new ReportCashFacts([Cash(-10, 100m), Cash(3, 200m), Cash(12, 50.5m), Cash(90, 0m)], 80m, 2));

        Assert.Equal(new ReportCashFigures(350.5m, 4, 80m, 2, 5m), figures);
    }

    [Fact]
    public void FiguresOf_NothingCollected_HasNoAverage() =>
        Assert.Null(ReportCollectionsRules.FiguresOf(new ReportCashFacts([], 0m, 0)).AverageDaysToCollect);

    [Fact]
    public void SharesOf_ChannelCardTransferAndCash_GroupsTheWallets()
    {
        var shares = ReportCollectionsRules.SharesOf(
        [
            Cash(0, 580m, source: BookingSource.Airbnb),
            Cash(0, 200m),
            Cash(0, 70m, PaymentMethod.ApplePay),
            Cash(0, 110m, PaymentMethod.BankTransfer),
            Cash(0, 40m, PaymentMethod.CashOnArrival),
        ]);

        Assert.Equal(
            [(ReportPaidWith.Channel, 0.58m), (ReportPaidWith.Card, 0.27m), (ReportPaidWith.BankTransfer, 0.11m), (ReportPaidWith.Cash, 0.04m)],
            shares.Select(s => (s.Method, s.Share!.Value)));
    }

    [Theory]
    [InlineData(-3, ReportBalanceAge.NotYetDue)]
    [InlineData(0, ReportBalanceAge.NotYetDue)]
    [InlineData(1, ReportBalanceAge.UpTo30Days)]
    [InlineData(30, ReportBalanceAge.UpTo30Days)]
    [InlineData(31, ReportBalanceAge.From31To60Days)]
    [InlineData(60, ReportBalanceAge.From31To60Days)]
    [InlineData(61, ReportBalanceAge.Over60Days)]
    public void AgeOf_DaysSinceDeparture_FallsInItsBucket(int days, ReportBalanceAge expected) =>
        Assert.Equal(expected, ReportCollectionsRules.AgeOf(ReportCollectionsRules.DaysOverdue(Today.AddDays(-days), Today)));

    [Fact]
    public void AgingOf_Balances_NamesTheGuestOnlyWhenAlone()
    {
        var aging = ReportCollectionsRules.AgingOf(
        [
            Balance(new DateOnly(2026, 11, 16), 495m, "Lena Prova"),
            Balance(new DateOnly(2026, 12, 29), 412m, "Nora Prova"),
            Balance(new DateOnly(2026, 12, 22), 548m, "Paul Prova"),
        ]);

        Assert.Equal([960m, 0m, 495m, 0m], aging.Select(a => a.Amount));
        Assert.Equal([null, null, "Lena Prova", null], aging.Select(a => a.OnlyGuestName));
    }

    [Theory]
    [InlineData(-5, HostBalanceBasis.Payments, ReportBalanceAction.Remind)]
    [InlineData(0, HostBalanceBasis.Payments, ReportBalanceAction.RecordPayment)]
    [InlineData(4, HostBalanceBasis.Payments, ReportBalanceAction.SendPaymentLink)]
    [InlineData(-5, HostBalanceBasis.ChannelManager, ReportBalanceAction.None)]
    public void ActionOf_DepartureAndSource_OffersOnlyWhatCasaZenCanDo(int days, HostBalanceBasis basis, ReportBalanceAction expected)
    {
        var checkOut = Today.AddDays(days);
        var row = new HostBalanceRow(
            Guid.NewGuid(), "TEST01", Guid.NewGuid(), "Torretta", BookingSource.Direct, checkOut.AddDays(-2), checkOut, "EUR", 100m, 0m, 100m,
            HostCollectionsRules.IsOverdue(checkOut, Today), basis);

        Assert.Equal(expected, ReportCollectionsRules.ActionOf(row, Today));
    }
}
