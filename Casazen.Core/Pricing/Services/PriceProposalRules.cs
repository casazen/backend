using System.Globalization;
using Casazen.Core.Calendar.Contracts;
using Casazen.Core.Calendar.Services;
using Casazen.Core.Options;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Enums;
using Casazen.Core.Services;

namespace Casazen.Core.Pricing.Services;

/// <summary>What the price of the nights of a house comes from.</summary>
/// <param name="House">The price of the house, its weekend surcharge and its minimum stay.</param>
/// <param name="Seasonal">The prices of the configurator a person already applied.</param>
/// <param name="Written">The rules written on the calendar.</param>
/// <param name="Configurator"><c>null</c> when it is not asked.</param>
public sealed record PriceFacts(
    OctorateCalendarProperty House,
    IReadOnlyDictionary<DateOnly, decimal> Seasonal,
    IReadOnlyDictionary<DateOnly, DayRuleValues> Written,
    IReadOnlySet<DateOnly> Taken,
    SeasonalPricingRules? Configurator = null)
{
    public Guid PropertyId { get; init; }

    public RevenueLimits Limits { get; init; } = RevenueLimits.None;
}

public static class PriceProposalRules
{
    public static IReadOnlyList<PriceNight> NightsOf(PriceProposalRequest request, DateOnly today, PriceFacts facts)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(facts);

        var nights = new List<PriceNight>();
        for (var night = request.From < today ? today : request.From; night <= request.To; night = night.AddDays(1))
        {
            if (request.DaysOfWeek is { Count: > 0 } days && !days.Contains(night.DayOfWeek))
                continue;

            var rule = facts.Written.TryGetValue(night, out var written) ? written : DayRuleValues.None;
            var before = EffectiveOf(night, rule, facts);
            var (asked, why) = AfterOf(request, night, rule, before, facts);
            var (after, hold) = WithinTheStrategy(night, rule, before, asked, facts);
            nights.Add(new PriceNight(night, before, after, after == before && why is not PriceReason.WrittenByHand ? PriceReason.Same : why, facts.Taken.Contains(night)) { Hold = hold });
        }

        return nights;
    }

    /// <summary>The names of the periods that left nights as they were, in the order of the calendar.</summary>
    public static IReadOnlyList<string> LeftOutFor(IReadOnlyList<PriceProposalHouse> houses, RevenueLimits limits)
    {
        ArgumentNullException.ThrowIfNull(houses);
        ArgumentNullException.ThrowIfNull(limits);

        var leftOut = houses.SelectMany(house => house.Nights.Where(night => night.Hold == RevenueHold.LeftOut).Select(night => (house.PropertyId, night.Date))).ToList();
        return
        [
            .. limits.Periods
                .Where(period => leftOut.Any(night => period.From <= night.Date && night.Date <= period.To && period.Covers(night.PropertyId) && limits.DemandOf(night.PropertyId, night.Date) == period.Demand))
                .OrderBy(period => period.From)
                .Select(period => period.Name)
                .Distinct(StringComparer.Ordinal),
        ];
    }

    public static CalendarProposalMark MarkOf(IReadOnlyList<PriceProposalHouse> houses)
    {
        ArgumentNullException.ThrowIfNull(houses);
        return CalendarProposalMark.Of(houses.Select(house => (house.PropertyId, house.Nights.Select(night => (night.Date, Text(night.Before), Text(night.After))))));
    }

    /// <summary>
    /// The changes of the calendar that write the proposal of a house: one for each price, over the widest period it covers alone, so the channel manager receives as few as possible.
    /// </summary>
    public static IReadOnlyList<CalendarChangeRequest> ChangesOf(PriceProposalHouse house, PriceProposalMode mode)
    {
        ArgumentNullException.ThrowIfNull(house);

        return
        [
            .. house.Nights.Where(night => night.Changes)
                // Going back to the price of the house past a limit is a price of its own: with nothing written the night would have the price of the house.
                .GroupBy(night => mode == PriceProposalMode.Clear && night.Hold == RevenueHold.None ? (decimal?)null : night.After)
                .SelectMany(group => CalendarChangePeriods.Widest(group.Select(night => night.Date)).Select(period => new CalendarChangeRequest(
                    [house.PropertyId], period.From, period.To, period.Days,
                    new DayRulePatch(Price: group.Key is { } price ? FieldPatch<decimal>.Set(price) : FieldPatch<decimal>.Clear))))
                .OrderBy(change => change.From),
        ];
    }

    private static (decimal After, PriceReason Why) AfterOf(PriceProposalRequest request, DateOnly night, DayRuleValues rule, decimal before, PriceFacts facts)
    {
        if (request.Mode == PriceProposalMode.Clear)
            return (EffectiveOf(night, rule with { Price = null }, facts), PriceReason.BackToHousePrice);

        // A price somebody wrote on the calendar is a choice: only who asks for it replaces it.
        if (request.Mode == PriceProposalMode.Suggested && rule.Price is not null && !request.ReplaceWrittenByHand)
            return (before, PriceReason.WrittenByHand);

        var (price, why) = request.Mode switch
        {
            PriceProposalMode.Suggested => Suggested(night, before, facts),
            PriceProposalMode.Percent => (before * (1 + (request.Value ?? 0) / 100m), PriceReason.Asked),
            _ => (request.Value ?? before, PriceReason.Asked),
        };
        if (why == PriceReason.Same)
            return (before, why);

        if (request.NotBelow is { } least && price < least)
            price = least;
        if (request.NotAbove is { } most && price > most)
            price = most;
        price = DayRuleRules.RoundPrice(price);
        DayRuleRules.EnsureValid(new DayRuleValues(Price: price));
        return (price, why);
    }

    private static (decimal After, RevenueHold Hold) WithinTheStrategy(DateOnly night, DayRuleValues rule, decimal before, decimal asked, PriceFacts facts)
    {
        if (asked == before || !facts.Limits.IsSet)
            return (asked, RevenueHold.None);

        if (facts.Limits.DemandOf(facts.PropertyId, night) is { } demand && (demand == RevenueDemand.High ? asked < before : asked > before))
            return (before, RevenueHold.LeftOut);

        var held = facts.Limits.HoldPrice(facts.PropertyId, before, asked, EffectiveOf(night, rule with { Price = null }, facts));
        return (held.Price, held.Limited ? RevenueHold.Limited : RevenueHold.None);
    }

    private static (decimal Price, PriceReason Why) Suggested(DateOnly night, decimal before, PriceFacts facts)
    {
        var day = SeasonalPriceCalculator.Suggest(night, facts.House.NightlyRate, facts.Configurator ?? throw new InvalidOperationException("The configurator of the house is missing."));
        return day.Rule switch
        {
            SeasonalPriceRule.HighSeason => (day.SuggestedPrice, PriceReason.HighSeason),
            SeasonalPriceRule.LowSeason => (day.SuggestedPrice, PriceReason.LowSeason),
            SeasonalPriceRule.Holiday => (day.SuggestedPrice, PriceReason.Holiday),
            // Its plain price would also erase the weekend surcharge: a night without a rule stays as it is.
            _ => (before, PriceReason.Same),
        };
    }

    private static decimal EffectiveOf(DateOnly night, DayRuleValues rule, PriceFacts facts) =>
        CalendarChangeRules.EffectiveOf(night, rule, facts.Seasonal, facts.House).PriceCents / 100m;

    private static string Text(decimal price) => price.ToString("0.00", CultureInfo.InvariantCulture);
}
