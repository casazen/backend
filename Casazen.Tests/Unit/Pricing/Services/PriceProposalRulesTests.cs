using Casazen.Core.Exceptions;
using Casazen.Core.Pricing;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Enums;
using Casazen.Core.Pricing.Services;
using Casazen.Core.Services;
using Xunit;

namespace Casazen.Tests.Unit.Pricing.Services;

public class PriceProposalRulesTests
{
    private static readonly DateOnly Monday = new(2027, 7, 5);
    private static readonly DateOnly LongAgo = new(2027, 1, 1);

    [Theory]
    [InlineData(10, 110)]
    [InlineData(-12.5, 87.5)]
    [InlineData(0.004, 100)]
    public void Percent_StartsFromThePriceOfTheNight(double percent, double expected)
    {
        var night = Assert.Single(NightsOf(PriceProposalMode.Percent, 1, value: (decimal)percent));

        Assert.Equal((100m, (decimal)expected), (night.Before, night.After));
    }

    [Fact]
    public void Limits_HoldThePriceOnBothSides()
    {
        var down = NightsOf(PriceProposalMode.Percent, 1, value: -50, change: request => request with { NotBelow = 80 });
        var up = NightsOf(PriceProposalMode.Percent, 1, value: 50, change: request => request with { NotAbove = 120 });

        Assert.Equal((80m, 120m), (down[0].After, up[0].After));
    }

    [Fact]
    public void Suggested_FollowsTheSeasonsAndLeavesWhatAPersonWrote()
    {
        var written = new Dictionary<DateOnly, DayRuleValues> { [Monday.AddDays(1)] = new(Price: 180m) };
        var kept = NightsOf(PriceProposalMode.Suggested, 3, written: written);
        var replaced = NightsOf(PriceProposalMode.Suggested, 3, written: written, change: request => request with { ReplaceWrittenByHand = true });

        Assert.Equal([135m, 180m, 135m], kept.Select(night => night.After));
        Assert.Equal([PriceReason.HighSeason, PriceReason.WrittenByHand, PriceReason.HighSeason], kept.Select(night => night.Why));
        Assert.Equal([135m, 135m, 135m], replaced.Select(night => night.After));
    }

    [Fact]
    public void Suggested_OutOfTheSeasons_KeepsTheWeekendSurcharge()
    {
        var saturday = new DateOnly(2027, 4, 10);
        var nights = PriceProposalRules.NightsOf(
            new PriceProposalRequest([Guid.NewGuid()], saturday, saturday, PriceProposalMode.Suggested), LongAgo, Facts(surcharge: 20) with { Configurator = Seasons });

        Assert.Equal((120m, 120m, PriceReason.Same), (nights[0].Before, nights[0].After, nights[0].Why));
    }

    [Fact]
    public void NightsGone_AreNeverProposed()
    {
        var nights = PriceProposalRules.NightsOf(new PriceProposalRequest([Guid.NewGuid()], Monday, Monday.AddDays(3), PriceProposalMode.Set) { Value = 90 }, Monday.AddDays(2), Facts());

        Assert.Equal([Monday.AddDays(2), Monday.AddDays(3)], nights.Select(night => night.Date));
    }

    [Fact]
    public void Clear_GoesBackToThePriceOfTheHouse()
    {
        var nights = NightsOf(PriceProposalMode.Clear, 1, written: new Dictionary<DateOnly, DayRuleValues> { [Monday] = new(Price: 180m) });

        Assert.Equal((180m, 100m, PriceReason.BackToHousePrice), (nights[0].Before, nights[0].After, nights[0].Why));
        Assert.Equal(FieldPatch<decimal>.Clear, Assert.Single(PriceProposalRules.ChangesOf(House(nights), PriceProposalMode.Clear)).Patch.Price);
    }

    [Fact]
    public void Price_OutOfTheCalendarLimits_IsRefused() =>
        Assert.Throws<DomainRuleException>(() => NightsOf(PriceProposalMode.Percent, 1, value: -100));

    [Fact]
    public void Changes_CoverTheSameNightsWithAsFewRowsAsPossible()
    {
        var week = NightsOf(PriceProposalMode.Set, 7, value: 90);
        var weekends = NightsOf(PriceProposalMode.Set, 14, value: 90, change: request => request with { DaysOfWeek = new HashSet<DayOfWeek> { DayOfWeek.Friday, DayOfWeek.Saturday } });
        var broken = NightsOf(PriceProposalMode.Set, 7, value: 90, written: new Dictionary<DateOnly, DayRuleValues> { [Monday.AddDays(3)] = new(Price: 90m) });

        var whole = Assert.Single(PriceProposalRules.ChangesOf(House(week), PriceProposalMode.Set));
        Assert.Equal((Monday, Monday.AddDays(6)), (whole.From, whole.To));
        Assert.Null(whole.DaysOfWeek);
        Assert.Equal([DayOfWeek.Friday, DayOfWeek.Saturday], Assert.Single(PriceProposalRules.ChangesOf(House(weekends), PriceProposalMode.Set)).DaysOfWeek!.Order());
        Assert.Equal(
            broken.Where(night => night.Changes).Select(night => night.Date),
            PriceProposalRules.ChangesOf(House(broken), PriceProposalMode.Set).SelectMany(DatesOf).Order());
    }

    [Fact]
    public void Mark_ChangesWithThePricesOnBothSidesAndNotWithTheOrderOfTheHouses()
    {
        var (first, second) = (House(NightsOf(PriceProposalMode.Set, 3, value: 90)), House(NightsOf(PriceProposalMode.Set, 3, value: 95)));
        var moved = first with { Nights = [.. first.Nights.Select(night => night with { Before = 101 })] };

        Assert.Equal(PriceProposalRules.MarkOf([first, second]), PriceProposalRules.MarkOf([second, first]));
        Assert.NotEqual(PriceProposalRules.MarkOf([first]).Before, PriceProposalRules.MarkOf([moved]).Before);
        Assert.Equal(PriceProposalRules.MarkOf([first]).After, PriceProposalRules.MarkOf([moved]).After);
    }

    [Theory]
    [InlineData(PriceProposalMode.Percent, -40, 80, RevenueHold.Limited)]
    [InlineData(PriceProposalMode.Percent, -10, 90, RevenueHold.None)]
    [InlineData(PriceProposalMode.Percent, 60, 130, RevenueHold.Limited)]
    [InlineData(PriceProposalMode.Set, 70, 80, RevenueHold.Limited)]
    public void Strategy_StopsAChangeAtItsLimits(PriceProposalMode mode, double value, double expected, RevenueHold hold)
    {
        var nights = UnderTheStrategy(mode, (decimal)value, new RevenueStrategyValues(MaxDropPercent: 20, MaxRaisePercent: 30));

        Assert.All(nights, night => Assert.Equal(((decimal)expected, hold), (night.After, night.Hold)));
    }

    [Fact]
    public void Strategy_TheStricterLimitWins()
    {
        var values = new RevenueStrategyValues(MaxDropPercent: 20);

        Assert.All(UnderTheStrategy(PriceProposalMode.Percent, -40, values, change: request => request with { NotBelow = 90 }), night => Assert.Equal(90m, night.After));
        Assert.All(UnderTheStrategy(PriceProposalMode.Percent, -40, values, change: request => request with { NotBelow = 50 }), night => Assert.Equal(80m, night.After));
    }

    [Fact]
    public void Strategy_TheLargestDropIsMeasuredOnThePriceOfTheHouse_SoManyDropsNeverAddUp()
    {
        var written = Enumerable.Range(0, 3).ToDictionary(day => Monday.AddDays(day), _ => new DayRuleValues(Price: 82m));

        Assert.All(UnderTheStrategy(PriceProposalMode.Percent, -15, new RevenueStrategyValues(MaxDropPercent: 20), written: written), night => Assert.Equal(80m, night.After));
    }

    [Fact]
    public void Strategy_NightsOfAPeriod_StayAsTheyAreOnlyAgainstTheirDemand()
    {
        RevenuePeriodView[] fair = [new(Guid.NewGuid(), "Fiera TEST", Monday.AddDays(1), Monday.AddDays(1), RevenueDemand.High, null)];

        var down = UnderTheStrategy(PriceProposalMode.Percent, -10, new RevenueStrategyValues(), fair);
        var up = UnderTheStrategy(PriceProposalMode.Percent, 10, new RevenueStrategyValues(), fair);

        Assert.Equal([(90m, RevenueHold.None), (100m, RevenueHold.LeftOut), (90m, RevenueHold.None)], down.Select(night => (night.After, night.Hold)));
        Assert.All(up, night => Assert.Equal((110m, RevenueHold.None), (night.After, night.Hold)));
        var house = House(down);
        Assert.Equal(["Fiera TEST"], PriceProposalRules.LeftOutFor([house], new RevenueLimits(new RevenueStrategyValues(), [], fair)));
        Assert.Empty(PriceProposalRules.LeftOutFor([House(up)], new RevenueLimits(new RevenueStrategyValues(), [], fair)));
    }

    [Fact]
    public void Strategy_BackToAHousePriceUnderTheFloor_WritesTheFloor()
    {
        var written = Enumerable.Range(0, 3).ToDictionary(day => Monday.AddDays(day), _ => new DayRuleValues(Price: 180m));

        var nights = UnderTheStrategy(PriceProposalMode.Clear, null, new RevenueStrategyValues(), written: written, floor: 120m);

        Assert.All(nights, night => Assert.Equal((120m, RevenueHold.Limited), (night.After, night.Hold)));
        Assert.Equal(FieldPatch<decimal>.Set(120m), Assert.Single(PriceProposalRules.ChangesOf(House(nights), PriceProposalMode.Clear)).Patch.Price);
    }

    private static IReadOnlyList<PriceNight> UnderTheStrategy(
        PriceProposalMode mode, decimal? value, RevenueStrategyValues values, IReadOnlyList<RevenuePeriodView>? periods = null, IReadOnlyDictionary<DateOnly, DayRuleValues>? written = null,
        decimal? floor = null, Func<PriceProposalRequest, PriceProposalRequest>? change = null)
    {
        var house = Guid.NewGuid();
        var request = new PriceProposalRequest([house], Monday, Monday.AddDays(2), mode) { Value = value };
        return PriceProposalRules.NightsOf(
            change?.Invoke(request) ?? request, LongAgo, Facts(written) with { PropertyId = house, Limits = new RevenueLimits(values, [new RevenueHouseLimit(house, floor, null)], periods ?? []) });
    }

    private static IEnumerable<DateOnly> DatesOf(CalendarChangeRequest change) =>
        Enumerable.Range(0, change.To.DayNumber - change.From.DayNumber + 1).Select(change.From.AddDays).Where(date => change.DaysOfWeek is null || change.DaysOfWeek.Contains(date.DayOfWeek));

    private static readonly SeasonalPricingRules Seasons = new(true, [7, 8], 1.35m, [11], 0.8m, false, 1m);

    private static PriceFacts Facts(IReadOnlyDictionary<DateOnly, DayRuleValues>? written = null, decimal surcharge = 0) =>
        new(new OctorateCalendarProperty(100m, surcharge, null), new Dictionary<DateOnly, decimal>(), written ?? new Dictionary<DateOnly, DayRuleValues>(), new HashSet<DateOnly>(), Seasons);

    private static IReadOnlyList<PriceNight> NightsOf(
        PriceProposalMode mode, int nights, decimal? value = null, IReadOnlyDictionary<DateOnly, DayRuleValues>? written = null, Func<PriceProposalRequest, PriceProposalRequest>? change = null)
    {
        var request = new PriceProposalRequest([Guid.NewGuid()], Monday, Monday.AddDays(nights - 1), mode) { Value = value };
        return PriceProposalRules.NightsOf(change?.Invoke(request) ?? request, LongAgo, Facts(written));
    }

    private static PriceProposalHouse House(IReadOnlyList<PriceNight> nights) => new(Guid.NewGuid(), "Casa TEST", "EUR", nights, [], false);
}
