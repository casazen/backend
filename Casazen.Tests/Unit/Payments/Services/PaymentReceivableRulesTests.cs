using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities;
using Casazen.Core.Payments.Services;
using Casazen.Web.Payments.DTOs;
using Xunit;

namespace Casazen.Tests.Unit.Payments.Services;

public class PaymentReceivableRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);

    private static PaymentReceivableStay Stay(
        string currency, DateTime checkIn, decimal total, decimal paid = 0m, bool channelCollects = false, string timezone = "Europe/Rome",
        DateTime? linkSentAt = null, string code = "AAAAA-00001")
    {
        checkIn = DateTime.SpecifyKind(checkIn, DateTimeKind.Utc);
        var payments = paid > 0m
            ? new[] { new BookingMoneyPayment(PaymentStatus.Completed, paid, 0m, checkIn.AddDays(-10), true) }
            : Array.Empty<BookingMoneyPayment>();
        var facts = new BookingMoneyFacts(
            total, total, 0m, 0m, currency, channelCollects, channelCollects ? true : null, null, DateOnly.FromDateTime(checkIn), timezone, payments);
        return new PaymentReceivableStay(
            Guid.NewGuid(), code, Guid.NewGuid(), "Villa Lago TEST", timezone, "Ospite Di Prova", checkIn, checkIn.AddDays(2), linkSentAt,
            BookingMoney.Summarize(facts));
    }

    [Fact]
    public void Build_GuestRows_AreOverdueAfterArrival_DueSoonWithinAWeek_UpcomingLater()
    {
        var arrived = Stay("EUR", new DateTime(2026, 12, 15), 400m, paid: 100m, code: "A");
        var soon = Stay("EUR", new DateTime(2026, 12, 20), 200m, code: "B");
        var later = Stay("EUR", new DateTime(2027, 1, 20), 300m, code: "C");
        var paid = Stay("EUR", new DateTime(2026, 12, 16), 300m, paid: 300m, code: "D");

        var rows = PaymentReceivableRules.Build([later, soon, arrived, paid], Now);

        Assert.Equal(["A", "B", "C"], rows.Select(r => r.BookingCode));
        Assert.Equal(
            [PaymentReceivableStatus.Overdue, PaymentReceivableStatus.DueSoon, PaymentReceivableStatus.Upcoming],
            rows.Select(r => r.Status));
        Assert.Equal(300m, rows[0].Amount);
        Assert.All(rows, r => Assert.Equal(BookingMoneyPayer.Guest, r.Payer));
        Assert.Equal(new DateOnly(2026, 12, 15), rows[0].DueDate);
    }

    [Fact]
    public void Build_ChannelCollects_IsAChannelRow_NeverOverdue()
    {
        var channel = Stay("EUR", new DateTime(2026, 12, 10), 900m, channelCollects: true, linkSentAt: Now);

        var row = Assert.Single(PaymentReceivableRules.Build([channel], Now));

        Assert.Equal(BookingMoneyPayer.Channel, row.Payer);
        Assert.Equal(PaymentReceivableStatus.FromChannel, row.Status);
        Assert.Null(row.PaymentLinkSentAt);
    }

    [Fact]
    public void Build_ReadsTodayOnTheCalendarOfTheHouse()
    {
        var lateUtc = new DateTime(2026, 12, 18, 23, 30, 0, DateTimeKind.Utc);
        var rome = Stay("EUR", new DateTime(2026, 12, 18), 100m, code: "R");
        var newYork = Stay("USD", new DateTime(2026, 12, 18), 100m, timezone: "America/New_York", code: "N");

        var rows = PaymentReceivableRules.Build([rome, newYork], lateUtc);

        Assert.Equal(PaymentReceivableStatus.Overdue, rows.Single(r => r.BookingCode == "R").Status);
        Assert.Equal(PaymentReceivableStatus.DueSoon, rows.Single(r => r.BookingCode == "N").Status);
    }

    [Fact]
    public void Totals_ArePerCurrency_AndNeverAddCurrenciesUp()
    {
        var rows = PaymentReceivableRules.Build(
            [
                Stay("EUR", new DateTime(2026, 12, 15), 400m, paid: 100m),
                Stay("EUR", new DateTime(2026, 12, 20), 200m),
                Stay("CHF", new DateTime(2026, 12, 10), 500m),
            ],
            Now);

        var totals = PaymentReceivableRules.Totals(rows);

        Assert.Equal(
            [new PaymentReceivableCurrencyTotal("CHF", 500m, 1, 500m, 1), new PaymentReceivableCurrencyTotal("EUR", 500m, 2, 300m, 1)],
            totals);
    }

    [Theory]
    [InlineData(PaymentReceivableFilter.Overdue, new[] { "A" })]
    [InlineData(PaymentReceivableFilter.DueSoon, new[] { "B" })]
    [InlineData(PaymentReceivableFilter.LinkSent, new[] { "B" })]
    [InlineData(PaymentReceivableFilter.FromGuest, new[] { "A", "B" })]
    [InlineData(PaymentReceivableFilter.FromChannel, new[] { "C" })]
    [InlineData(PaymentReceivableFilter.All, new[] { "A", "C", "B" })]
    public void Filter_KeepsOnlyTheAskedRows(PaymentReceivableFilter filter, string[] expected)
    {
        var rows = PaymentReceivableRules.Build(
            [
                Stay("EUR", new DateTime(2026, 12, 15), 400m, code: "A"),
                Stay("EUR", new DateTime(2026, 12, 20), 200m, linkSentAt: Now, code: "B"),
                Stay("EUR", new DateTime(2026, 12, 19), 900m, channelCollects: true, code: "C"),
            ],
            Now);

        Assert.Equal(expected, PaymentReceivableRules.Filter(rows, filter).Select(r => r.BookingCode));
    }

    [Fact]
    public void Counts_CountEveryFilterOnTheSameRows()
    {
        var rows = PaymentReceivableRules.Build(
            [
                Stay("EUR", new DateTime(2026, 12, 15), 400m, code: "A"),
                Stay("EUR", new DateTime(2026, 12, 20), 200m, linkSentAt: Now, code: "B"),
                Stay("CHF", new DateTime(2026, 12, 19), 900m, channelCollects: true, code: "C"),
                Stay("EUR", new DateTime(2027, 1, 20), 300m, code: "D"),
            ],
            Now);

        var counts = PaymentReceivableRules.Counts(rows);

        Assert.Equal(4, counts[PaymentReceivableFilter.All]);
        Assert.Equal(1, counts[PaymentReceivableFilter.Overdue]);
        Assert.Equal(1, counts[PaymentReceivableFilter.DueSoon]);
        Assert.Equal(1, counts[PaymentReceivableFilter.LinkSent]);
        Assert.Equal(3, counts[PaymentReceivableFilter.FromGuest]);
        Assert.Equal(1, counts[PaymentReceivableFilter.FromChannel]);
        Assert.Equal(Enum.GetValues<PaymentReceivableFilter>().Length, counts.Count);
    }

    [Fact]
    public void PageDto_KeysTheCountsByTheFilterNames()
    {
        var list = new PaymentReceivableList([], 0, 1, 50, [], new Dictionary<PaymentReceivableFilter, int>
        {
            [PaymentReceivableFilter.All] = 5,
            [PaymentReceivableFilter.DueSoon] = 2,
        });

        var counts = PaymentReceivablePageDto.From(list).Counts;

        Assert.Equal(["all", "overdue", "due_soon", "link_sent", "from_guest", "from_channel"], counts.Keys);
        Assert.Equal(5, counts["all"]);
        Assert.Equal(2, counts["due_soon"]);
        Assert.Equal(0, counts["overdue"]);
    }

    [Theory]
    [InlineData(null, PaymentReceivableFilter.All)]
    [InlineData("due_soon", PaymentReceivableFilter.DueSoon)]
    [InlineData("FROM_CHANNEL", PaymentReceivableFilter.FromChannel)]
    public void TryParseFilter_ReadsTheSnakeCaseNames(string? value, PaymentReceivableFilter expected)
    {
        Assert.True(PaymentReceivableDtoNames.TryParseFilter(value, out var filter));
        Assert.Equal(expected, filter);
    }

    [Fact]
    public void TryParseFilter_RefusesAnUnknownName() => Assert.False(PaymentReceivableDtoNames.TryParseFilter("late", out _));
}
