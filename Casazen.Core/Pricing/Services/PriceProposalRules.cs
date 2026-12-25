using System.Globalization;
using System.Text;
using Casazen.Core.Options;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Utilities;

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
    SeasonalPricingRules? Configurator = null);

public static class PriceProposalRules
{
    public const int MaxHouses = 10;

    public const int MaxNights = 184;

    private const int MarkLength = 16;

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
            var (after, why) = AfterOf(request, night, rule, before, facts);
            nights.Add(new PriceNight(night, before, after, after == before && why is not PriceReason.WrittenByHand ? PriceReason.Same : why, facts.Taken.Contains(night)));
        }

        return nights;
    }

    public static PriceProposalMark MarkOf(IReadOnlyList<PriceProposalHouse> houses)
    {
        ArgumentNullException.ThrowIfNull(houses);
        return new PriceProposalMark(HashOf(houses, night => night.Before), HashOf(houses, night => night.After));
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
                .GroupBy(night => mode == PriceProposalMode.Clear ? (decimal?)null : night.After)
                .SelectMany(group => PeriodsOf([.. group]).Select(period => new CalendarChangeRequest(
                    [house.PropertyId], period.From, period.To, period.Days,
                    new DayRulePatch(Price: group.Key is { } price ? FieldPatch<decimal>.Set(price) : FieldPatch<decimal>.Clear))))
                .OrderBy(change => change.From),
        ];
    }

    private static IEnumerable<(DateOnly From, DateOnly To, IReadOnlySet<DayOfWeek>? Days)> PeriodsOf(IReadOnlyList<PriceNight> nights)
    {
        var (first, last) = (nights[0].Date, nights[^1].Date);
        var dates = nights.Select(night => night.Date).ToHashSet();
        var days = dates.Select(date => date.DayOfWeek).ToHashSet();
        var whole = Enumerable.Range(0, last.DayNumber - first.DayNumber + 1).Select(first.AddDays).Where(date => days.Contains(date.DayOfWeek)).All(dates.Contains);
        if (whole)
        {
            yield return (first, last, days.Count == 7 || dates.Count == last.DayNumber - first.DayNumber + 1 ? null : days);
            yield break;
        }

        // Nights nobody asked about may sit in between: they end a run, so they are never written.
        var start = first;
        for (var date = first; date <= last; date = date.AddDays(1))
        {
            if (!dates.Contains(date))
                continue;
            if (date == first || !dates.Contains(date.AddDays(-1)))
                start = date;
            if (!dates.Contains(date.AddDays(1)))
                yield return (start, date, null);
        }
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

    private static string HashOf(IReadOnlyList<PriceProposalHouse> houses, Func<PriceNight, decimal> price)
    {
        var text = new StringBuilder();
        foreach (var house in houses.OrderBy(house => house.PropertyId))
        {
            text.Append(house.PropertyId.ToString("N"));
            foreach (var night in house.Nights)
                text.Append(CultureInfo.InvariantCulture, $"|{night.Date:yyyyMMdd}={price(night):0.00}");
            text.Append('\n');
        }

        return LetterCode.Of(text.ToString(), MarkLength);
    }
}
