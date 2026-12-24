using Casazen.Core.Dashboard.Entities;
using Casazen.Core.Dashboard.Reports;
using Xunit;

namespace Casazen.Tests.Unit.Dashboard.Reports;

public sealed class ReportEmailScheduleTests
{
    private static DateOnly Day(int month, int day) => new(2026, month, day);

    [Fact]
    public void DuePeriod_FirstOfTheMonth_IsTheMonthBefore()
    {
        Assert.Equal(new ReportPeriod(Day(2, 1), Day(2, 28)), ReportEmailSchedule.DuePeriod(ReportEmailFrequency.Monthly, Day(2, 10), Day(3, 1)));
        Assert.Equal(new ReportPeriod(new DateOnly(2025, 12, 1), new DateOnly(2025, 12, 31)),
            ReportEmailSchedule.DuePeriod(ReportEmailFrequency.Monthly, new DateOnly(2025, 12, 5), Day(1, 1)));
    }

    [Fact]
    public void DuePeriod_Monday_IsTheWeekBefore()
    {
        // 7 December 2026 is a Monday.
        Assert.Equal(new ReportPeriod(Day(11, 30), Day(12, 6)), ReportEmailSchedule.DuePeriod(ReportEmailFrequency.Weekly, Day(12, 2), Day(12, 7)));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void DuePeriod_MissedDay_IsMadeUpForThreeDays(int day, bool due)
    {
        Assert.Equal(due, ReportEmailSchedule.DuePeriod(ReportEmailFrequency.Monthly, Day(5, 20), Day(6, day)) is not null);
    }

    [Fact]
    public void DuePeriod_TurnedOnTheSameDay_WaitsForTheNextOne()
    {
        Assert.Null(ReportEmailSchedule.DuePeriod(ReportEmailFrequency.Monthly, Day(6, 1), Day(6, 2)));
        Assert.Equal(Day(7, 1), ReportEmailSchedule.NextDayOf(ReportEmailFrequency.Monthly, Day(6, 1)));
        Assert.Equal(Day(12, 14), ReportEmailSchedule.NextDayOf(ReportEmailFrequency.Weekly, Day(12, 7)));
    }
}
