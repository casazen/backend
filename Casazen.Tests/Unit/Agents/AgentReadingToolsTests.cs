using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Tools;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentReadingToolsTests
{
    private static readonly DateOnly First = new(2026, 7, 1);

    [Fact]
    public void FreePeriods_NothingTaken_IsTheWholePeriod() =>
        Assert.Equal([(First, First.AddDays(10))], CalendarAvailabilityTool.FreePeriods(First, First.AddDays(10), []));

    // The day a stay ends another one can begin: it is the first day of the free period.
    [Fact]
    public void FreePeriods_BetweenTwoStays_StartsTheDayOfTheDeparture()
    {
        var free = CalendarAvailabilityTool.FreePeriods(First, First.AddDays(10), [(First.AddDays(2), First.AddDays(4)), (First.AddDays(7), First.AddDays(9))]);

        Assert.Equal([(First, First.AddDays(2)), (First.AddDays(4), First.AddDays(7)), (First.AddDays(9), First.AddDays(10))], free);
    }

    [Fact]
    public void FreePeriods_StaysThatTouchOrOverlap_LeaveNothingBetweenThem()
    {
        var free = CalendarAvailabilityTool.FreePeriods(First, First.AddDays(10), [(First.AddDays(3), First.AddDays(8)), (First.AddDays(1), First.AddDays(3)), (First.AddDays(4), First.AddDays(6))]);

        Assert.Equal([(First, First.AddDays(1)), (First.AddDays(8), First.AddDays(10))], free);
    }

    [Fact]
    public void FreePeriods_StayAcrossTheEdges_LeavesNothing() =>
        Assert.Empty(CalendarAvailabilityTool.FreePeriods(First, First.AddDays(5), [(First.AddDays(-3), First.AddDays(9))]));

    [Fact]
    public void HouseTime_GoesAndComesBackOnTheClockOfTheHouse()
    {
        var utc = new DateTime(2026, 7, 1, 8, 30, 0, DateTimeKind.Utc);

        Assert.Equal("2026-07-01T10:30", HouseTime.Of(utc, "Europe/Rome"));
        Assert.Equal(utc, HouseTime.ToUtc(HouseTime.Parse("2026-07-01T10:30")!.Value, "Europe/Rome"));
        Assert.Equal(utc.AddHours(1), HouseTime.ToUtc(HouseTime.Parse("2026-07-01T10:30")!.Value, "Europe/London"));
        Assert.Null(HouseTime.Parse("2026-07-01 10:30"));
        Assert.Null(HouseTime.Of(null, "Europe/Rome"));
    }

    [Fact]
    public void HouseScope_AsksOnlyForTheHousesOfTheFlow()
    {
        var (mine, other) = (Guid.NewGuid(), Guid.NewGuid());
        var some = new HouseScope(null!, [mine]);
        var all = new HouseScope(null!, null);

        Assert.Equal([mine], some.Ask(null));
        Assert.Empty(some.Ask(other));
        Assert.True(some.Contains(mine));
        Assert.False(some.Contains(other));
        Assert.False(some.Contains(null));
        Assert.Equal([null], all.Ask(null));
        Assert.Equal([other], all.Ask(other));
        Assert.True(all.Contains(null));
    }

    [Fact]
    public void SupplierRequestStates_CoverEveryStateBothWays()
    {
        foreach (var state in Enum.GetValues<SupplierRequestState>())
            Assert.Equal(state, SupplierRequestStates.Of(SupplierRequestStates.ToStatus(state)));
        Assert.Equal("\"inProgress\"", AgentJson.Serialize(SupplierRequestState.InProgress));
    }
}
