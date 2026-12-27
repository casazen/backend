using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Enums;
using Casazen.Core.Pricing.Services;
using Xunit;

namespace Casazen.Tests.Unit.Pricing.Services;

public class RevenueLimitsTests
{
    private static readonly Guid House = Guid.NewGuid();

    private static readonly Guid OtherHouse = Guid.NewGuid();

    [Theory]
    [InlineData(100, 90, 90, false)]
    [InlineData(100, 80, 80, false)]
    [InlineData(100, 70, 80, true)]
    [InlineData(100, 110, 110, false)]
    [InlineData(100, 130, 130, false)]
    [InlineData(100, 150, 130, true)]
    [InlineData(100, 100, 100, false)]
    public void HoldPrice_Percents_AreMeasuredOnTheHousePrice(double current, double asked, double allowed, bool limited)
    {
        var limits = Limits(new RevenueStrategyValues(MaxDropPercent: 20, MaxRaisePercent: 30));

        Assert.Equal(new HeldPrice((decimal)allowed, limited), limits.HoldPrice(House, (decimal)current, (decimal)asked, housePrice: 100m));
    }

    [Fact]
    public void HoldPrice_ManySmallDrops_NeverPassTheLimit()
    {
        var limits = Limits(new RevenueStrategyValues(MaxDropPercent: 20));
        var price = 100m;

        for (var time = 0; time < 10; time++)
            price = limits.HoldPrice(House, price, price * 0.9m, housePrice: 100m).Price;

        Assert.Equal(80m, price);
    }

    [Theory]
    [InlineData(75, 60, 75)]
    [InlineData(80, 60, 80)]
    [InlineData(140, 160, 140)]
    [InlineData(130, 160, 130)]
    public void HoldPrice_NightAlreadyPastTheLimit_StaysAsItIs(double current, double asked, double allowed)
    {
        var limits = Limits(new RevenueStrategyValues(MaxDropPercent: 20, MaxRaisePercent: 30));

        Assert.Equal(new HeldPrice((decimal)allowed, true), limits.HoldPrice(House, (decimal)current, (decimal)asked, housePrice: 100m));
    }

    [Theory]
    [InlineData(75, 78)]
    [InlineData(140, 135)]
    public void HoldPrice_NightPastTheLimitComingBack_IsNotHeld(double current, double asked)
    {
        var limits = Limits(new RevenueStrategyValues(MaxDropPercent: 20, MaxRaisePercent: 30));

        Assert.Equal(new HeldPrice((decimal)asked, false), limits.HoldPrice(House, (decimal)current, (decimal)asked, housePrice: 100m));
    }

    [Theory]
    [InlineData(90, null, 60, 90)]
    [InlineData(70, null, 60, 80)]
    [InlineData(null, 120, 200, 120)]
    [InlineData(null, 150, 200, 130)]
    public void HoldPrice_HouseAndPercentTogether_TheStricterWins(int? floor, int? ceiling, int asked, int allowed)
    {
        var limits = Limits(new RevenueStrategyValues(MaxDropPercent: 20, MaxRaisePercent: 30), new RevenueHouseLimit(House, floor, ceiling));

        Assert.Equal(new HeldPrice(allowed, true), limits.HoldPrice(House, 100m, asked, housePrice: 100m));
    }

    [Fact]
    public void HoldPrice_FloorAndCeilingAlone_BoundOnlyTheirHouse()
    {
        var limits = Limits(new RevenueStrategyValues(), new RevenueHouseLimit(House, 90m, 110m));

        Assert.Equal(new HeldPrice(90m, true), limits.HoldPrice(House, 100m, 10m, housePrice: 100m));
        Assert.Equal(new HeldPrice(110m, true), limits.HoldPrice(House, 100m, 500m, housePrice: 100m));
        Assert.Equal(new HeldPrice(10m, false), limits.HoldPrice(OtherHouse, 100m, 10m, housePrice: 100m));
        Assert.Equal(new HeldPrice(500m, false), limits.HoldPrice(OtherHouse, 100m, 500m, housePrice: 100m));
    }

    [Fact]
    public void HoldPrice_BasePriceUnderTheFloor_ADropLeavesTheNightAndARaiseIsAllowed()
    {
        var limits = Limits(new RevenueStrategyValues(), new RevenueHouseLimit(House, 150m, null));

        Assert.Equal(new HeldPrice(140m, true), limits.HoldPrice(House, 140m, 120m, housePrice: 140m));
        Assert.Equal(new HeldPrice(145m, false), limits.HoldPrice(House, 140m, 145m, housePrice: 140m));
    }

    [Fact]
    public void HoldPrice_BoundIsRoundedToCentsLikeEveryPrice()
    {
        var limits = Limits(new RevenueStrategyValues(MaxDropPercent: 15, MaxRaisePercent: 15));

        Assert.Equal(new HeldPrice(84.99m, true), limits.HoldPrice(House, 99.99m, 10m, housePrice: 99.99m));
        Assert.Equal(new HeldPrice(114.99m, true), limits.HoldPrice(House, 99.99m, 500m, housePrice: 99.99m));
        Assert.Equal(new HeldPrice(84.99m, false), limits.HoldPrice(House, 99.99m, 99.99m * 0.85m, housePrice: 99.99m));
    }

    [Fact]
    public void HoldPrice_HouseWithoutABasePrice_IsBoundOnlyByFloorAndCeiling()
    {
        var limits = Limits(new RevenueStrategyValues(MaxDropPercent: 20, MaxRaisePercent: 30), new RevenueHouseLimit(House, 50m, null));

        Assert.Equal(new HeldPrice(120m, false), limits.HoldPrice(House, 100m, 120m, housePrice: 0m));
        Assert.Equal(new HeldPrice(50m, true), limits.HoldPrice(House, 100m, 20m, housePrice: 0m));
    }

    [Theory]
    [InlineData(2, 5, 1, 2, true)]
    [InlineData(2, 5, 2, 2, false)]
    [InlineData(2, 5, 5, 5, false)]
    [InlineData(2, 5, 9, 5, true)]
    [InlineData(null, 5, 1, 1, false)]
    [InlineData(2, null, 30, 30, false)]
    [InlineData(null, null, 14, 14, false)]
    public void HoldMinNights_StaysBetweenTheTwoNumbers(int? atLeast, int? atMost, int asked, int allowed, bool limited)
    {
        var limits = Limits(new RevenueStrategyValues(MinNightsAtLeast: atLeast, MinNightsAtMost: atMost));

        Assert.Equal(new HeldMinNights(allowed, limited), limits.HoldMinNights(asked));
    }

    [Theory]
    [InlineData(3, null, 5, 1, 3, true)]
    [InlineData(3, null, 2, 1, 2, true)]
    [InlineData(null, 3, 2, 7, 3, true)]
    [InlineData(null, 3, 5, 7, 5, true)]
    [InlineData(2, 5, 5, 4, 4, false)]
    [InlineData(2, 5, 3, 3, 3, false)]
    [InlineData(3, null, 2, 2, 2, false)]
    [InlineData(null, 3, 5, 5, 5, false)]
    public void HoldMinNights_SlowsAChangeDownAndNeverTurnsItRound(int? atLeast, int? atMost, int current, int asked, int allowed, bool limited)
    {
        var limits = Limits(new RevenueStrategyValues(MinNightsAtLeast: atLeast, MinNightsAtMost: atMost));

        Assert.Equal(new HeldMinNights(allowed, limited), limits.HoldMinNights(current, asked));
    }

    [Theory]
    [InlineData("2027-06-19", null)]
    [InlineData("2027-06-20", RevenueDemand.High)]
    [InlineData("2027-06-24", RevenueDemand.High)]
    [InlineData("2027-06-25", null)]
    public void DemandOf_BothEndsOfThePeriodCount(string night, RevenueDemand? demand)
    {
        var limits = WithPeriods(Period("Sagra TEST", "2027-06-20", "2027-06-24", RevenueDemand.High, House));

        Assert.Equal(demand, limits.DemandOf(House, Day(night)));
        Assert.Null(limits.DemandOf(OtherHouse, Day(night)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DemandOf_PeriodsOverlap_HighWinsInAnyOrder(bool highFirst)
    {
        var high = Period("Fiera TEST", "2027-11-10", "2027-11-12", RevenueDemand.High, House);
        var low = Period("Novembre TEST", "2027-11-03", "2027-11-30", RevenueDemand.Low);
        var limits = highFirst ? WithPeriods(high, low) : WithPeriods(low, high);

        Assert.Equal(RevenueDemand.High, limits.DemandOf(House, Day("2027-11-11")));
        Assert.Equal(RevenueDemand.Low, limits.DemandOf(House, Day("2027-11-13")));
        Assert.Equal(RevenueDemand.Low, limits.DemandOf(OtherHouse, Day("2027-11-11")));
    }

    [Fact]
    public void Periods_WhoseHousesWereAllDeleted_TouchNoHouse()
    {
        var limits = new RevenueLimits(
            new RevenueStrategyValues(), [], [new RevenuePeriodView(Guid.NewGuid(), "Fiera TEST", Day("2027-06-20"), Day("2027-06-24"), RevenueDemand.High, [])]);

        Assert.Null(limits.DemandOf(House, Day("2027-06-21")));
        Assert.Empty(limits.PeriodsTouching([House], Day("2027-06-01"), Day("2027-06-30")));
    }

    [Fact]
    public void PeriodsTouching_TakesTheOnesOfTheHousesInsideTheWindow()
    {
        var limits = WithPeriods(
            Period("Sagra TEST", "2027-06-20", "2027-06-24", RevenueDemand.High, House),
            Period("Fiera TEST", "2027-06-20", "2027-06-24", RevenueDemand.High, OtherHouse),
            Period("Estate TEST", "2027-07-01", "2027-08-31", RevenueDemand.High),
            Period("Novembre TEST", "2027-11-03", "2027-11-30", RevenueDemand.Low));

        Assert.Equal(["Sagra TEST", "Estate TEST"], NamesOf(limits, [House], "2027-06-24", "2027-07-01"));
        Assert.Equal(["Sagra TEST", "Fiera TEST"], NamesOf(limits, [House, OtherHouse], "2027-06-01", "2027-06-30"));
        Assert.Empty(NamesOf(limits, [House], "2027-06-25", "2027-06-30"));
        Assert.Empty(NamesOf(limits, [], "2027-01-01", "2027-12-31"));
    }

    [Fact]
    public void None_ChangesNothing()
    {
        var none = RevenueLimits.None;

        Assert.False(none.IsSet);
        Assert.Equal(new RevenueStrategyValues(RevenuePriority.Balanced), none.Values);
        Assert.Equal(new HeldPrice(0.01m, false), none.HoldPrice(House, 100m, 0.01m, 100m));
        Assert.Equal(new HeldPrice(9999m, false), none.HoldPrice(House, 100m, 9999m, 100m));
        Assert.Equal(new HeldMinNights(30, false), none.HoldMinNights(30));
        Assert.Null(none.DemandOf(House, Day("2027-06-20")));
        Assert.Empty(none.PeriodsTouching([House], DateOnly.MinValue, DateOnly.MaxValue));
        Assert.Equal(new RevenueHouseLimit(House, null, null), none.HouseLimitOf(House));
    }

    private static RevenueLimits Limits(RevenueStrategyValues values, params RevenueHouseLimit[] houses) => new(values, houses, []);

    private static RevenueLimits WithPeriods(params RevenuePeriodView[] periods) => new(new RevenueStrategyValues(), [], periods);

    private static RevenuePeriodView Period(string name, string from, string to, RevenueDemand demand, params Guid[] houses) =>
        new(Guid.NewGuid(), name, Day(from), Day(to), demand, houses.Length == 0 ? null : houses);

    private static IEnumerable<string> NamesOf(RevenueLimits limits, Guid[] houses, string from, string to) =>
        limits.PeriodsTouching(houses, Day(from), Day(to)).Select(period => period.Name);

    private static DateOnly Day(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
