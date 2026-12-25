using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Properties;
using Xunit;

namespace Casazen.Tests.Unit.Properties;

public class BedsToPrepareTests
{
    [Fact]
    public void For_NoBedsKnown_SaysNothing() => Assert.Null(BedsToPrepare.For([], guests: 2, children: 0));

    [Fact]
    public void For_FewGuests_LeavesTheOtherBedsAsTheyAre()
    {
        var plan = BedsToPrepare.For([new(BedType.Double, 1), new(BedType.Single, 2), new(BedType.SofaBed, 1)], guests: 2, children: 0);

        Assert.Equal([new RoomBed(BedType.Double, 1)], plan);
    }

    [Fact]
    public void For_MoreGuestsThanBeds_OpensTheSofaBedLast()
    {
        var plan = BedsToPrepare.For([new(BedType.SofaBed, 1), new(BedType.Single, 1), new(BedType.Double, 1)], guests: 5, children: 0);

        Assert.Equal([new RoomBed(BedType.Double, 1), new RoomBed(BedType.Single, 1), new RoomBed(BedType.SofaBed, 1)], plan);
    }

    [Fact]
    public void For_OddGuests_MakesOneMoreBed()
    {
        var plan = BedsToPrepare.For([new(BedType.Queen, 2)], guests: 3, children: 0);

        Assert.Equal([new RoomBed(BedType.Queen, 2)], plan);
    }

    [Fact]
    public void For_SameBedInTwoRooms_IsCountedTogether()
    {
        var plan = BedsToPrepare.For([new(BedType.Double, 1), new(BedType.Double, 1)], guests: 4, children: 0);

        Assert.Equal([new RoomBed(BedType.Double, 2)], plan);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void For_Cot_OnlyWhenChildrenCome(int children, bool cot)
    {
        var plan = BedsToPrepare.For([new(BedType.Double, 1), new(BedType.Crib, 1)], guests: 2, children);

        Assert.Equal(cot, plan!.Contains(new RoomBed(BedType.Crib, 1)));
    }
}
