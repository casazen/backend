using Casazen.Core.Calendar.Services;
using Casazen.Core.Services;
using Xunit;

namespace Casazen.Tests.Unit.Calendar.Services;

public class CalendarChangePeriodsTests
{
    private static readonly DateOnly Monday = new(2027, 7, 5);

    [Fact]
    public void Runs_JoinTheNightsThatFollowEachOtherWithTheSameValue()
    {
        (DateOnly Date, int Value)[] nights = [(Monday, 2), (Monday.AddDays(1), 2), (Monday.AddDays(2), 3), (Monday.AddDays(4), 3)];

        var runs = CalendarChangePeriods.Runs(nights, night => night.Date, night => night.Value);

        Assert.Equal(
            [(Monday, Monday.AddDays(1), 2, 2), (Monday.AddDays(2), Monday.AddDays(2), 1, 3), (Monday.AddDays(4), Monday.AddDays(4), 1, 3)],
            runs.Select(run => (run.From, run.To, run.Nights, run.Value)));
    }

    [Fact]
    public void Widest_IsOnePeriodWhenItHoldsOnlyTheNightsAsked()
    {
        var week = Enumerable.Range(0, 7).Select(Monday.AddDays).ToList();
        var weekends = Enumerable.Range(0, 14).Select(Monday.AddDays).Where(night => night.DayOfWeek is DayOfWeek.Friday or DayOfWeek.Saturday).ToList();

        Assert.Equal((Monday, Monday.AddDays(6), null), Assert.Single(CalendarChangePeriods.Widest(week)));
        var onWeekends = Assert.Single(CalendarChangePeriods.Widest(weekends));
        Assert.Equal((weekends[0], weekends[^1]), (onWeekends.From, onWeekends.To));
        Assert.Equal([DayOfWeek.Friday, DayOfWeek.Saturday], onWeekends.Days!.Order());
        Assert.Empty(CalendarChangePeriods.Widest([]));
    }

    [Fact]
    public void Widest_NeverHoldsANightNobodyAsked()
    {
        DateOnly[] broken = [Monday, Monday.AddDays(1), Monday.AddDays(7), Monday.AddDays(9)];

        var periods = CalendarChangePeriods.Widest(broken);

        Assert.Equal([(Monday, Monday.AddDays(1)), (Monday.AddDays(7), Monday.AddDays(7)), (Monday.AddDays(9), Monday.AddDays(9))], periods.Select(period => (period.From, period.To)));
        Assert.All(periods, period => Assert.Null(period.Days));
    }

    [Fact]
    public void Together_TheSameChangeOfMoreHousesIsOneChange()
    {
        var (sea, lake, hill) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var two = new DayRulePatch(MinNights: FieldPatch<int>.Set(2));
        CalendarChangeRequest[] all =
        [
            new([sea], Monday, Monday.AddDays(1), null, two),
            new([lake], Monday, Monday.AddDays(1), null, two),
            new([hill], Monday, Monday.AddDays(1), null, new DayRulePatch(MinNights: FieldPatch<int>.Set(3))),
            new([hill], Monday.AddDays(3), Monday.AddDays(4), null, two),
        ];

        var together = CalendarChangePeriods.Together(all).ToList();

        Assert.Equal(3, together.Count);
        Assert.Equal([sea, lake], together[0].PropertyIds);
        Assert.Equal([[hill], [hill]], together.Skip(1).Select(change => change.PropertyIds));
    }
}
