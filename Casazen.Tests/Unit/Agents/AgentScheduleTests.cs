using Casazen.Core.Agents;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentScheduleTests
{
    private static DateTime Utc(int month, int day, int hour, int minute = 0) => new(2027, month, day, hour, minute, 0, DateTimeKind.Utc);

    [Fact]
    public void Next_EveryDay_IsTodayWhenTheHourHasToCome()
    {
        Assert.Equal(Utc(1, 12, 7), AgentSchedule.Next([], new TimeOnly(8, 0), Utc(1, 12, 6)));
        Assert.Equal(Utc(1, 13, 7), AgentSchedule.Next([], new TimeOnly(8, 0), Utc(1, 12, 7)));
    }

    [Fact]
    public void Next_FollowsTheClockOfRomeAcrossTheChangeOfHour()
    {
        Assert.Equal(Utc(3, 27, 7), AgentSchedule.Next([], new TimeOnly(8, 0), Utc(3, 26, 12)));
        Assert.Equal(Utc(3, 28, 6), AgentSchedule.Next([], new TimeOnly(8, 0), Utc(3, 27, 12)));
    }

    [Fact]
    public void Next_OnGivenDays_SkipsTheOthers()
    {
        // 12 January 2027 is a Tuesday.
        Assert.Equal(Utc(1, 17, 7), AgentSchedule.Next([7], new TimeOnly(8, 0), Utc(1, 12, 6)));
        Assert.Equal(Utc(1, 19, 7), AgentSchedule.Next([2], new TimeOnly(8, 0), Utc(1, 12, 7)));
        Assert.Throws<ArgumentException>(() => AgentSchedule.Next([9], new TimeOnly(8, 0), Utc(1, 12, 6)));
    }
}
