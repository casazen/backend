using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Enums;
using Casazen.Core.Services;

namespace Casazen.Core.Pricing.Services;

public readonly record struct HeldPrice(decimal Price, bool Limited);

public readonly record struct HeldMinNights(int Nights, bool Limited);

public sealed class RevenueLimits
{
    public static RevenueLimits None { get; } = new(isSet: false, new RevenueStrategyValues(), [], []);

    private readonly Dictionary<Guid, RevenueHouseLimit> _houses;

    public RevenueLimits(RevenueStrategyValues values, IEnumerable<RevenueHouseLimit> houses, IReadOnlyList<RevenuePeriodView> periods)
        : this(isSet: true, values, houses, periods)
    {
    }

    private RevenueLimits(bool isSet, RevenueStrategyValues values, IEnumerable<RevenueHouseLimit> houses, IReadOnlyList<RevenuePeriodView> periods)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(houses);
        ArgumentNullException.ThrowIfNull(periods);

        IsSet = isSet;
        Values = values;
        Periods = periods;
        _houses = houses.ToDictionary(house => house.PropertyId);
    }

    public bool IsSet { get; }

    public RevenueStrategyValues Values { get; }

    public IReadOnlyList<RevenuePeriodView> Periods { get; }

    public RevenueHouseLimit HouseLimitOf(Guid propertyId) => _houses.GetValueOrDefault(propertyId) ?? new RevenueHouseLimit(propertyId, null, null);

    // The percents are measured on the price the night has with nothing written on the calendar: measured on the price of now, many small changes would add up past the limit.
    public HeldPrice HoldPrice(Guid propertyId, decimal currentPrice, decimal askedPrice, decimal housePrice)
    {
        var asked = DayRuleRules.RoundPrice(askedPrice);
        var (lowest, highest) = RangeOf(propertyId, housePrice);
        var held = asked;

        // A limit slows a change down and never turns it round: a night already past the limit stays as it is.
        if (asked < currentPrice && lowest is { } least)
            held = Math.Min(Math.Max(asked, least), currentPrice);
        else if (asked > currentPrice && highest is { } most)
            held = Math.Max(Math.Min(asked, most), currentPrice);

        return new HeldPrice(held, held != asked);
    }

    public HeldMinNights HoldMinNights(int askedNights)
    {
        var held = Math.Max(askedNights, Values.MinNightsAtLeast ?? askedNights);
        held = Math.Min(held, Values.MinNightsAtMost ?? held);
        return new HeldMinNights(held, held != askedNights);
    }

    public HeldMinNights HoldMinNights(int currentNights, int askedNights)
    {
        if (askedNights == currentNights)
            return new HeldMinNights(currentNights, false);

        var held = HoldMinNights(askedNights);
        var turnedRound = askedNights > currentNights ? held.Nights < currentNights : askedNights < currentNights && held.Nights > currentNights;
        return turnedRound ? held with { Nights = currentNights } : held;
    }

    public RevenueDemand? DemandOf(Guid propertyId, DateOnly night)
    {
        RevenueDemand? demand = null;
        foreach (var period in Periods.Where(period => period.From <= night && night <= period.To && period.Covers(propertyId)))
        {
            if (period.Demand == RevenueDemand.High)
                return RevenueDemand.High;
            demand = period.Demand;
        }

        return demand;
    }

    public IReadOnlyList<RevenuePeriodView> PeriodsTouching(IReadOnlyCollection<Guid> propertyIds, DateOnly from, DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(propertyIds);
        return [.. Periods.Where(period => period.From <= to && period.To >= from && propertyIds.Any(period.Covers))];
    }

    private (decimal? Lowest, decimal? Highest) RangeOf(Guid propertyId, decimal housePrice)
    {
        var house = HouseLimitOf(propertyId);

        // A house whose base price is still zero has nothing to measure a percent on.
        var measured = housePrice > 0;
        decimal? drop = measured && Values.MaxDropPercent is { } down ? DayRuleRules.RoundPrice(housePrice * (1 - down / 100m)) : null;
        decimal? raise = measured && Values.MaxRaisePercent is { } up ? DayRuleRules.RoundPrice(housePrice * (1 + up / 100m)) : null;
        return (new[] { house.PriceFloor, drop }.Max(), new[] { house.PriceCeiling, raise }.Min());
    }
}
