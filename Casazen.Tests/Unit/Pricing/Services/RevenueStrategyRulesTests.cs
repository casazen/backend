using Casazen.Core.Exceptions;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Entities;
using Casazen.Core.Pricing.Enums;
using Casazen.Core.Pricing.Services;
using Xunit;

namespace Casazen.Tests.Unit.Pricing.Services;

public class RevenueStrategyRulesTests
{
    private static readonly Guid House = Guid.NewGuid();

    public static TheoryData<RevenueStrategyValues, string, int, int> OutOfRange { get; } = new()
    {
        { new(TargetOccupancyPercent: 9), "targetOccupancyPercent", 10, 100 },
        { new(TargetOccupancyPercent: 101), "targetOccupancyPercent", 10, 100 },
        { new(LastMinuteDays: 0), "lastMinuteDays", 1, 60 },
        { new(LastMinuteDays: 61), "lastMinuteDays", 1, 60 },
        { new(MaxDropPercent: 0), "maxDropPercent", 1, 90 },
        { new(MaxDropPercent: 91), "maxDropPercent", 1, 90 },
        { new(MaxRaisePercent: 0), "maxRaisePercent", 1, 200 },
        { new(MaxRaisePercent: 201), "maxRaisePercent", 1, 200 },
        { new(MinNightsAtLeast: 0), "minNightsAtLeast", 1, 30 },
        { new(MinNightsAtMost: 31), "minNightsAtMost", 1, 30 },
    };

    [Theory]
    [MemberData(nameof(OutOfRange))]
    public void EnsureValues_OutOfRange_SaysTheFieldAndTheRange(RevenueStrategyValues values, string field, int lowest, int highest)
    {
        var error = Assert.Throws<DomainRuleException>(() => RevenueStrategyRules.EnsureValues(values));

        Assert.Equal((RevenueStrategyErrors.OutOfRange, "RevenueValueOutOfRange"), (error.Code, error.MessageKey));
        Assert.Equal(field, error.Extensions["field"]);
        Assert.Equal([(decimal)lowest, (decimal)highest], error.MessageArgs);
    }

    [Fact]
    public void EnsureValues_EmptyAndTheEndsOfTheRanges_AreAccepted()
    {
        RevenueStrategyRules.EnsureValues(new RevenueStrategyValues());
        RevenueStrategyRules.EnsureValues(new RevenueStrategyValues(RevenuePriority.Fill, 10, 1, 1, 1, 1, 1));
        RevenueStrategyRules.EnsureValues(new RevenueStrategyValues(RevenuePriority.Price, 100, 60, 90, 200, 30, 30));
    }

    [Fact]
    public void EnsureValues_AtLeastOverAtMost_IsRefused()
    {
        var error = Assert.Throws<DomainRuleException>(() => RevenueStrategyRules.EnsureValues(new RevenueStrategyValues(MinNightsAtLeast: 4, MinNightsAtMost: 3)));

        Assert.Equal((RevenueStrategyErrors.MinNightsReversed, "RevenueMinNightsReversed"), (error.Code, error.MessageKey));
    }

    [Theory]
    [InlineData("0", null, "priceFloor")]
    [InlineData("0.004", null, "priceFloor")]
    [InlineData("100000.01", null, "priceFloor")]
    [InlineData(null, "0", "priceCeiling")]
    [InlineData(null, "100001", "priceCeiling")]
    public void NormalizeLimit_PriceOutOfRange_SaysTheFieldAndTheHouse(string? floor, string? ceiling, string field)
    {
        var error = Assert.Throws<DomainRuleException>(() => RevenueStrategyRules.Normalize(new RevenueHouseLimit(House, Price(floor), Price(ceiling))));

        Assert.Equal(RevenueStrategyErrors.OutOfRange, error.Code);
        Assert.Equal((field, House), (error.Extensions["field"], error.Extensions["propertyId"]));
    }

    [Fact]
    public void NormalizeLimit_RoundsToCentsAndRefusesAFloorOverTheCeiling()
    {
        Assert.Equal(new RevenueHouseLimit(House, 100.13m, 100.13m), RevenueStrategyRules.Normalize(new RevenueHouseLimit(House, 100.125m, 100.13m)));
        Assert.Equal(new RevenueHouseLimit(House, null, null), RevenueStrategyRules.Normalize(new RevenueHouseLimit(House, null, null)));

        var error = Assert.Throws<DomainRuleException>(() => RevenueStrategyRules.Normalize(new RevenueHouseLimit(House, 200m, 199.99m)));
        Assert.Equal((RevenueStrategyErrors.FloorOverCeiling, "RevenueFloorOverCeiling"), (error.Code, error.MessageKey));
    }

    public static TheoryData<RevenuePeriodInput, string, string> WrongPeriods { get; } = new()
    {
        { Period(name: null), RevenueStrategyErrors.PeriodNameMissing, "name" },
        { Period(name: "   "), RevenueStrategyErrors.PeriodNameMissing, "name" },
        { Period(name: new string('a', RevenuePeriod.NameMaxLength + 1)), RevenueStrategyErrors.PeriodNameTooLong, "name" },
        { Period(days: 0), RevenueStrategyErrors.PeriodReversed, "to" },
        { Period(days: 367), RevenueStrategyErrors.PeriodTooLong, "to" },
        { Period() with { PropertyIds = [] }, RevenueStrategyErrors.PeriodHousesMissing, "propertyIds" },
        { Period() with { From = DateOnly.MinValue }, RevenueStrategyErrors.OutOfRange, "from" },
        { Period() with { To = DateOnly.MaxValue }, RevenueStrategyErrors.OutOfRange, "to" },
    };

    [Theory]
    [MemberData(nameof(WrongPeriods))]
    public void NormalizePeriod_Wrong_SaysTheRuleAndTheField(RevenuePeriodInput period, string code, string field)
    {
        var error = Assert.Throws<DomainRuleException>(() => RevenueStrategyRules.Normalize(period));

        Assert.Equal((code, field), (error.Code, error.Extensions["field"]));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(366)]
    public void NormalizePeriod_FromOneDayToAYear_IsAccepted(int days) => Assert.Equal(Period(days: days), RevenueStrategyRules.Normalize(Period(days: days)));

    [Fact]
    public void NormalizePeriod_TrimsTheNameAndWritesAHouseOnce()
    {
        var period = RevenueStrategyRules.Normalize(Period(name: "  Fiera TEST ") with { PropertyIds = [House, House] });

        Assert.Equal("Fiera TEST", period.Name);
        Assert.Equal([House], period.PropertyIds);
    }

    [Fact]
    public void EnsureRoomForPeriod_TheSixtyFirstIsRefused()
    {
        RevenueStrategyRules.EnsureRoomForPeriod(59);

        var error = Assert.Throws<DomainRuleException>(() => RevenueStrategyRules.EnsureRoomForPeriod(60));
        Assert.Equal((RevenueStrategyErrors.TooManyPeriods, "RevenuePeriodTooMany"), (error.Code, error.MessageKey));
        Assert.Equal([60], error.MessageArgs);
    }

    private static RevenuePeriodInput Period(string? name = "Fiera TEST", int days = 5)
    {
        var from = new DateOnly(2027, 3, 1);
        return new RevenuePeriodInput(name, from, from.AddDays(days - 1), RevenueDemand.High, null);
    }

    private static decimal? Price(string? text) => text is null ? null : decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
}
