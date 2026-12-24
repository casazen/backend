using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Xunit;

namespace Casazen.Tests.Unit.Dashboard.Reports;

public class ReportSuiteRulesTests
{
    private static readonly Guid House = Guid.Parse("0f0d5b0c-5c5e-4b7c-9d2e-2a0c7f1f9a01");

    private static DateTime Day(int year, int month, int day) => new(year, month, day, 0, 0, 0, DateTimeKind.Utc);

    private static ReportStay Stay(
        DateTime checkIn, DateTime checkOut, decimal price, BookingSource source = BookingSource.Direct, bool? hasPrice = null, DateTime? createdAt = null,
        DateTime? cancelledAt = null) =>
        new(Guid.NewGuid(), House, source, price, hasPrice ?? price > 0m, checkIn, checkOut, createdAt ?? checkIn.AddDays(-10), cancelledAt);

    private static ReportPropertyNights Nights(IEnumerable<DateTime> sold, IEnumerable<DateTime>? closed = null, DateTime? since = null) =>
        new(House, sold.ToHashSet(), new HashSet<DateTime>(), (closed ?? []).ToHashSet(), since ?? Day(2020, 1, 1));

    private static IEnumerable<DateTime> Range(DateTime from, int count) => Enumerable.Range(0, count).Select(i => from.AddDays(i));

    [Theory]
    [InlineData("2029-02-01", "2029-02-28", ReportComparison.Year, "2028-02-01", "2028-02-29")]
    [InlineData("2028-02-01", "2028-02-29", ReportComparison.Year, "2027-02-01", "2027-02-28")]
    [InlineData("2026-01-01", "2026-12-31", ReportComparison.Year, "2025-01-01", "2025-12-31")]
    [InlineData("2026-03-10", "2026-03-20", ReportComparison.Year, "2025-03-10", "2025-03-20")]
    [InlineData("2026-12-01", "2026-12-31", ReportComparison.Previous, "2026-11-01", "2026-11-30")]
    [InlineData("2028-01-01", "2028-12-31", ReportComparison.Previous, "2027-01-01", "2027-12-31")]
    [InlineData("2026-03-10", "2026-03-20", ReportComparison.Previous, "2026-02-27", "2026-03-09")]
    public void ComparisonOf_ReturnsTheDaysOfTheOtherPeriod(string from, string to, ReportComparison compare, string expectedFrom, string expectedTo)
    {
        var period = ReportSuitePeriods.ComparisonOf(DateOnly.Parse(from), DateOnly.Parse(to), compare)!;

        Assert.Equal(expectedFrom, period.From.ToString("yyyy-MM-dd"));
        Assert.Equal(expectedTo, period.To.AddDays(-1).ToString("yyyy-MM-dd"));
    }

    [Theory]
    [InlineData("2028-01-01", "2028-12-31", ReportComparison.Year)]
    [InlineData("2029-01-01", "2029-12-31", ReportComparison.Year)]
    [InlineData("2028-01-15", "2028-06-20", ReportComparison.Year)]
    [InlineData("2028-01-15", "2028-06-20", ReportComparison.Previous)]
    [InlineData("2028-01-01", "2028-06-30", ReportComparison.Previous)]
    [InlineData("2028-02-01", "2028-02-29", ReportComparison.Year)]
    public void BucketsOf_CoverBothPeriodsWithoutHolesOrOverlaps(string from, string to, ReportComparison compare)
    {
        var query = new ReportSuiteQuery(DateOnly.Parse(from), DateOnly.Parse(to), compare, [], null);
        var period = HostReportRules.PeriodOf(query.From, query.To);
        var comparison = ReportSuitePeriods.ComparisonOf(query.From, query.To, compare)!;

        var (_, buckets) = ReportSuitePeriods.BucketsOf(query, period, comparison);

        Assert.Equal(period.From, buckets[0].From);
        Assert.Equal(period.To, buckets[^1].To);
        Assert.Equal(comparison.From, buckets[0].ComparisonFrom);
        Assert.Equal(comparison.To, buckets[^1].ComparisonTo);
        for (var i = 1; i < buckets.Count; i++)
        {
            Assert.Equal(buckets[i - 1].To, buckets[i].From);
            Assert.Equal(buckets[i - 1].ComparisonTo, buckets[i].ComparisonFrom);
        }
    }

    [Fact]
    public void FiguresOf_StayAcrossTheEdge_CountsOnlyItsNightsInside()
    {
        // 30 December to 4 January: five nights, 500 €. Two of them are of the year.
        var stay = Stay(Day(2026, 12, 30), Day(2027, 1, 4), 500m);
        var nights = Nights(Range(Day(2026, 12, 30), 2));

        var figures = StayNights.FiguresOf([stay], [nights], Day(2026, 12, 1), Day(2027, 1, 1));

        Assert.Equal(200m, figures.Revenue);
        Assert.Equal(2, figures.SoldNights);
        Assert.Equal(31, figures.AvailableNights);
        Assert.Equal(100m, figures.Adr);
        Assert.Equal(6.45m, figures.RevPar);
    }

    [Fact]
    public void FiguresOf_StayWithoutAPrice_FillsNightsButLeavesTheAverageRateAlone()
    {
        var priced = Stay(Day(2026, 6, 1), Day(2026, 6, 5), 400m);
        var unknown = Stay(Day(2026, 6, 10), Day(2026, 6, 16), 0m, BookingSource.Airbnb);
        var nights = Nights(Range(Day(2026, 6, 1), 4).Concat(Range(Day(2026, 6, 10), 6)));

        var figures = StayNights.FiguresOf([priced, unknown], [nights], Day(2026, 6, 1), Day(2026, 7, 1));

        Assert.Equal(100m, figures.Adr);
        Assert.Equal(10, figures.SoldNights);
        Assert.Equal(1, figures.UnpricedStays);
        Assert.Equal(10m / 30m, figures.OccupancyRate);
    }

    [Fact]
    public void FiguresOf_ClosedNightsAndNightsBeforeTheProperty_AreNotAvailable()
    {
        var nights = Nights([], Range(Day(2026, 6, 28), 2), since: Day(2026, 6, 11));

        var figures = StayNights.FiguresOf([], [nights], Day(2026, 6, 1), Day(2026, 7, 1));

        Assert.Equal(18, figures.AvailableNights);
        Assert.Equal(2, figures.ClosedNights);
        Assert.Null(StayNights.FiguresOf([], [nights], Day(2026, 5, 1), Day(2026, 6, 1)).OccupancyRate);
    }

    [Fact]
    public void FiguresByWindow_RoundedRevenueAddsUpToTheTotal()
    {
        var stay = Stay(Day(2026, 6, 1), Day(2026, 6, 4), 100m);

        var figures = StayNights.FiguresByWindow(
            [stay], [], [(Day(2026, 6, 1), Day(2026, 6, 2)), (Day(2026, 6, 2), Day(2026, 6, 3)), (Day(2026, 6, 3), Day(2026, 6, 4))]);

        Assert.Equal([33.33m, 33.34m, 33.33m], figures.Select(f => f.Revenue));
    }

    [Fact]
    public void IsolatedNights_AreTheGapsShorterThanTheMinimumStay()
    {
        // Free: 1-2 (between stays), 6-8 (three nights, enough), 12 (one night before a closed one), and from 15 on (open end).
        var from = Day(2027, 1, 1);
        var sold = new[] { 3, 4, 5, 9, 10, 11 }.Select(d => Day(2027, 1, d)).Append(Day(2026, 12, 31));
        var nights = Nights(sold, [Day(2027, 1, 13), Day(2027, 1, 14)]);

        var isolated = ReportStayRules.IsolatedNights(nights, from.AddDays(-2), Day(2027, 1, 17), _ => 3);

        Assert.Equal([1, 2, 12], isolated.Select(d => d.Day).Order());
    }

    [Fact]
    public void OnBooksAt_CountsWhatTheHostHadThatDay()
    {
        var sameDay = Day(2025, 12, 18);

        Assert.True(ReportStayRules.OnBooksAt(Stay(Day(2026, 1, 5), Day(2026, 1, 8), 300m, createdAt: Day(2025, 12, 1)), sameDay));
        Assert.True(ReportStayRules.OnBooksAt(
            Stay(Day(2026, 1, 5), Day(2026, 1, 8), 300m, createdAt: Day(2025, 12, 1), cancelledAt: Day(2025, 12, 30)), sameDay));
        Assert.False(ReportStayRules.OnBooksAt(
            Stay(Day(2026, 1, 5), Day(2026, 1, 8), 300m, createdAt: Day(2025, 12, 1), cancelledAt: Day(2025, 12, 10)), sameDay));
        Assert.False(ReportStayRules.OnBooksAt(Stay(Day(2026, 1, 5), Day(2026, 1, 8), 300m, createdAt: Day(2025, 12, 20)), sameDay));
    }

    [Fact]
    public void ChannelRows_CutTheCommissionByNightAndTellWhatIsNotKnown()
    {
        var period = new HostDashboardPeriod(HostDashboardPeriodKind.Custom, Day(2026, 1, 1), Day(2027, 1, 1));
        var airbnb = Stay(Day(2026, 12, 30), Day(2027, 1, 3), 400m, BookingSource.Airbnb);
        var booking = Stay(Day(2026, 6, 1), Day(2026, 6, 4), 300m, BookingSource.BookingCom);
        var phone = Stay(Day(2026, 7, 1), Day(2026, 7, 6), 500m, BookingSource.Manual);
        var agoda = Stay(Day(2026, 8, 1), Day(2026, 8, 2), 0m, BookingSource.Agoda);
        var commissions = new Dictionary<Guid, ReportStayCommission>
        {
            [airbnb.Id] = new(60m, false),
            [booking.Id] = new(45m, true),
            [phone.Id] = new(0m, false),
            [agoda.Id] = new(null, false),
        };

        var (totals, rows) = ReportChannelRules.RowsOf(
            [airbnb, booking, phone, agoda], commissions, new Dictionary<ReportChannel, int> { [ReportChannel.BookingCom] = 1 }, period);

        Assert.Equal([ReportChannel.Airbnb, ReportChannel.BookingCom, ReportChannel.Direct, ReportChannel.Other], rows.Select(r => r.Channel));
        Assert.Equal((200m, 30m, 170m, 85m), (rows[0].Revenue, rows[0].Commission, rows[0].Net, rows[0].NetPerNight));
        Assert.Equal((0.5m, 1), (rows[1].CancellationRate, rows[1].EstimatedStays));
        Assert.Equal((0.5m, 100m), (rows[2].Share, rows[2].NetPerNight));
        Assert.Equal((1, null), (rows[3].UnknownStays, rows[3].NetPerNight));
        Assert.Equal((1000m, 75m, 925m, 0.5m, 0.2m), (totals.Revenue, totals.Commission, totals.Net, totals.DirectShare, totals.CancellationRate));
    }

    [Fact]
    public void WeekPartOf_SplitsFridayAndSaturdayFromTheOtherNights()
    {
        // Thursday 4 June to Sunday 7 June 2026: one night of the week, two of the week-end.
        var stay = Stay(Day(2026, 6, 4), Day(2026, 6, 7), 300m);
        var period = new HostDashboardPeriod(HostDashboardPeriodKind.Custom, Day(2026, 6, 1), Day(2026, 6, 15));
        var nights = Nights(Range(Day(2026, 6, 4), 3));

        var weekend = ReportStayStatistics.WeekPartOf([stay], [nights], period, weekend: true);
        var week = ReportStayStatistics.WeekPartOf([stay], [nights], period, weekend: false);

        Assert.Equal((2, 4, 0.5m, 100m), (weekend.SoldNights, weekend.AvailableNights, weekend.OccupancyRate, weekend.Adr));
        Assert.Equal((1, 10, 0.1m, 100m, 10m), (week.SoldNights, week.AvailableNights, week.OccupancyRate, week.Adr, week.PointValue));
    }

    [Fact]
    public void AveragesOf_UseWholeStaysAndOnlyTheBookingsOfTheSiteForTheAdvance()
    {
        var site = Stay(Day(2026, 6, 10), Day(2026, 6, 14), 400m, createdAt: new DateTime(2026, 5, 31, 22, 30, 0, DateTimeKind.Utc));
        var portal = Stay(Day(2026, 6, 20), Day(2026, 6, 22), 300m, BookingSource.Airbnb, createdAt: Day(2026, 1, 1));
        var unknown = Stay(Day(2026, 6, 25), Day(2026, 6, 28), 0m, BookingSource.Airbnb);

        var averages = ReportStayStatistics.AveragesOf([site, portal, unknown]);

        // Half past midnight of 1 June in Rome: nine days before.
        Assert.Equal((350m, 3m, 9m, 1), (averages.StayValue, averages.StayNights, averages.LeadDays, averages.LeadStays));
    }

    [Fact]
    public void PickupOf_AStayMadeAndCancelledInTheSameDays_LeavesTheBalanceAtZero()
    {
        var since = Day(2026, 12, 11);
        var property = new ReportSuiteProperty(House, "Casa Test", "EUR", true, Day(2024, 1, 1), null, null, null, Day(2024, 1, 1));
        var there = Stay(Day(2027, 1, 1), Day(2027, 1, 4), 300m, createdAt: Day(2026, 12, 12));
        var gone = Stay(Day(2027, 2, 1), Day(2027, 2, 3), 200m, createdAt: Day(2026, 12, 13), cancelledAt: Day(2026, 12, 14));
        var old = Stay(Day(2027, 3, 1), Day(2027, 3, 2), 90m, createdAt: Day(2026, 11, 1), cancelledAt: Day(2026, 12, 15));

        var row = Assert.Single(ReportStayStatistics.PickupOf([there, gone, old], [property], since));

        Assert.Equal((5, 500m, 3, 290m, 210m), (row.NewNights, row.NewRevenue, row.LostNights, row.LostRevenue, row.Balance));
    }
}
