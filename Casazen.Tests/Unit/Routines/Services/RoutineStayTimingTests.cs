using Casazen.Core.Entities.Enums;
using Casazen.Core.Routines.Services;
using Casazen.Core.Utilities;
using Xunit;

namespace Casazen.Tests.Unit.Routines.Services;

public class RoutineStayTimingTests
{
    private static readonly TimeZoneInfo Rome = RomeCalendar.ZoneOf("Europe/Rome");

    private static StayTriggerClock Stay(bool arrived = false, bool departed = false) =>
        new(new DateOnly(2026, 12, 20), new DateOnly(2026, 12, 23), new TimeOnly(15, 0), new TimeOnly(10, 0), Rome, arrived, departed);

    [Fact]
    public void DueAtUtc_ShiftsTheTimeOfThePropertyOnItsClock()
    {
        Assert.Equal(new DateTime(2026, 12, 23, 11, 0, 0, DateTimeKind.Utc), RoutineStayTiming.DueAtUtc(false, false, 2, new DateOnly(2026, 12, 23), new TimeOnly(10, 0), Rome));
        Assert.Equal(new DateTime(2026, 12, 18, 14, 0, 0, DateTimeKind.Utc), RoutineStayTiming.DueAtUtc(true, true, 48, new DateOnly(2026, 12, 20), new TimeOnly(15, 0), Rome));
    }

    [Fact]
    public void DueAtUtc_WithoutATime_CountsTheStartOfTheDay()
    {
        Assert.Equal(new DateTime(2026, 12, 22, 23, 0, 0, DateTimeKind.Utc), RoutineStayTiming.DueAtUtc(false, false, 0, new DateOnly(2026, 12, 23), null, Rome));
    }

    [Theory]
    [InlineData(RoutineEventType.AfterCheckout, 0, "2026-12-23T09:30:00Z", true)]
    [InlineData(RoutineEventType.AfterCheckout, 0, "2026-12-23T09:59:00Z", true)]
    [InlineData(RoutineEventType.AfterCheckout, 0, "2026-12-23T10:00:00Z", false)]
    [InlineData(RoutineEventType.BeforeCheckout, 24, "2026-12-22T09:00:00Z", true)]
    [InlineData(RoutineEventType.BeforeCheckout, 24, "2026-12-22T12:00:00Z", false)]
    [InlineData(RoutineEventType.BeforeCheckin, 48, "2026-12-19T09:00:00Z", false)]
    [InlineData(RoutineEventType.AfterCheckin, 2, "2026-12-20T15:00:00Z", true)]
    public void StillToRun_ATimeTrigger_RunsUntilItsDueTimeAndTheLag(RoutineEventType type, int offset, string now, bool expected)
    {
        var at = DateTime.Parse(now, null, System.Globalization.DateTimeStyles.AdjustToUniversal);

        Assert.Equal(expected, RoutineStayTiming.StillToRun(type, offset, Stay(), at));
    }

    [Fact]
    public void StillToRun_ATimeTriggerWithoutAnOffset_NeverRuns()
    {
        Assert.False(RoutineStayTiming.StillToRun(RoutineEventType.AfterCheckout, null, Stay(), new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Theory]
    [InlineData(RoutineEventType.CheckoutOccurred, false, true)]
    [InlineData(RoutineEventType.CheckoutOccurred, true, false)]
    [InlineData(RoutineEventType.CheckinOccurred, false, true)]
    [InlineData(RoutineEventType.BookingConfirmed, false, false)]
    [InlineData(RoutineEventType.BookingNew, false, false)]
    public void StillToRun_AnEventOfTheStay_RunsOnlyIfItHasNotHappened(RoutineEventType type, bool departed, bool expected)
    {
        Assert.Equal(expected, RoutineStayTiming.StillToRun(type, null, Stay(arrived: departed, departed: departed), new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void StillToRun_CheckInRoutine_WaitsForItsOutcomeThenGivesTheWorkBack()
    {
        var arrivedAt = new DateTime(2026, 12, 20, 15, 0, 0, DateTimeKind.Utc);
        var arrived = Stay(arrived: true) with { ArrivedAtUtc = arrivedAt };

        Assert.True(RoutineStayTiming.StillToRun(RoutineEventType.CheckinOccurred, null, arrived, arrivedAt.AddMinutes(20)));
        Assert.False(RoutineStayTiming.StillToRun(RoutineEventType.CheckinOccurred, null, arrived, arrivedAt.AddHours(2)));
    }

    [Theory]
    [InlineData(RoutineEventType.CheckinOccurred, 21)]
    [InlineData(RoutineEventType.CheckoutOccurred, 24)]
    public void StillToRun_NobodyRecordedTheEventOnItsDay_GivesTheWorkBack(RoutineEventType type, int day)
    {
        Assert.False(RoutineStayTiming.StillToRun(type, null, Stay(), new DateTime(2026, 12, day, 8, 0, 0, DateTimeKind.Utc)));
    }
}
