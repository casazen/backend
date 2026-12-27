using System.Globalization;
using Casazen.Core.Calendar.Contracts;
using Casazen.Core.Pricing.Enums;
using Casazen.Core.Pricing.Services;
using Casazen.Core.Services;

namespace Casazen.Core.Calendar.Services;

/// <param name="Written">The rules written on the calendar, also around the period when the gaps are looked for.</param>
public sealed record CalendarRuleFacts(int? HouseMinNights, IReadOnlyDictionary<DateOnly, DayRuleValues> Written, IReadOnlySet<DateOnly> Taken)
{
    public RevenueLimits Limits { get; init; } = RevenueLimits.None;
}

public static class CalendarRuleProposalRules
{
    public static IReadOnlyList<CalendarRuleNight> NightsOf(CalendarRuleRequest request, DateOnly today, CalendarRuleFacts facts)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(facts);

        if (request.To < today)
            return [];
        if (request.Mode == CalendarRuleMode.FillGaps)
            return GapsOf(request, today, facts);

        return
        [
            .. Days(request.From < today ? today : request.From, request.To)
                .Where(night => request.DaysOfWeek is not { Count: > 0 } days || days.Contains(night.DayOfWeek))
                .Select(night => request is { Mode: CalendarRuleMode.MinNights, MinNights: { } asked }
                    ? WithMinNights(night, asked, facts)
                    // Going back to the minimum of the house is not held: that number is the choice of a person.
                    : NightOf(night, PatchOf(request.Mode, request.MinNights), facts)),
        ];
    }

    private static CalendarRuleNight WithMinNights(DateOnly night, int asked, CalendarRuleFacts facts)
    {
        var current = StateOf(RuleOf(night, facts), facts).MinNights;
        var held = facts.Limits.HoldMinNights(current, asked);
        // A night that stays as it is gets no rule of its own: it would no longer follow the minimum of the house.
        var patch = held.Limited && held.Nights == current ? new DayRulePatch() : PatchOf(CalendarRuleMode.MinNights, held.Nights);
        return NightOf(night, patch, facts) with { Hold = held.Limited ? RevenueHold.Limited : RevenueHold.None };
    }

    public static CalendarProposalMark MarkOf(IReadOnlyList<CalendarRuleHouse> houses)
    {
        ArgumentNullException.ThrowIfNull(houses);
        return CalendarProposalMark.Of(houses.Select(house => (house.PropertyId, house.Nights.Select(night => (night.Date, Text(night.Before), Text(night.After))))));
    }

    public static IReadOnlyList<CalendarChangeRequest> ChangesOf(CalendarRuleHouse house, CalendarRuleRequest request)
    {
        ArgumentNullException.ThrowIfNull(house);
        ArgumentNullException.ThrowIfNull(request);

        var changed = house.Nights.Where(night => night.Changes).ToList();
        return request.Mode == CalendarRuleMode.FillGaps
            ? [.. CalendarChangePeriods.Runs(changed, night => night.Date, night => night.After.MinNights)
                .Select(gap => new CalendarChangeRequest([house.PropertyId], gap.From, gap.To, null, PatchOf(request.Mode, gap.Value)))]
            : [.. CalendarChangePeriods.Widest(changed.Select(night => night.Date))
                .Select(period => new CalendarChangeRequest([house.PropertyId], period.From, period.To, period.Days, PatchOf(request.Mode, changed[0].After.MinNights)))];
    }

    private static List<CalendarRuleNight> GapsOf(CalendarRuleRequest request, DateOnly today, CalendarRuleFacts facts)
    {
        var (from, to) = FreeStretchRules.Around(request.From, request.To, today);
        var read = Days(from, to).ToList();
        var asLongAs = FreeStretchRules.Of([.. read.Select(night => new StretchNight(night, IsFree(night, facts), StateOf(RuleOf(night, facts), facts).MinNights))], today)
            .Where(gap => gap.TooShort && gap.To >= request.From && gap.From <= request.To && CanBeSoldAsOne(gap, today, facts))
            .SelectMany(gap => Days(gap.From, gap.To).Select(night => (Night: night, gap.Nights)))
            .ToDictionary(gap => gap.Night, gap => (Asked: gap.Nights, Held: facts.Limits.HoldMinNights(gap.Nights)));
        return [.. read.Select(night => !asLongAs.TryGetValue(night, out var gap)
            ? NightOf(night, new DayRulePatch(), facts)
            // A minimum longer than the gap would leave it as nobody can book it.
            : gap.Held.Nights > gap.Asked
                ? NightOf(night, new DayRulePatch(), facts) with { Hold = RevenueHold.LeftOut }
                : NightOf(night, PatchOf(request.Mode, gap.Held.Nights), facts) with { InFilledGap = true, Hold = gap.Held.Limited ? RevenueHold.Limited : RevenueHold.None })];
    }

    private static bool CanBeSoldAsOne(FreeStretch gap, DateOnly today, CalendarRuleFacts facts)
    {
        var rules = new Dictionary<DateOnly, DayRuleValues>(facts.Written);
        foreach (var night in Days(gap.From, gap.To))
            rules[night] = RuleOf(night, facts) with { MinNights = gap.Nights };
        if (Days(gap.From, gap.To).Any(night => DayRuleRules.Validate(rules[night]) is not null))
            return false;

        // A stay too far away to be booked today will be bookable later. Any other refusal would leave the gap as it is, whatever its minimum.
        return DayRuleStayChecks.FirstViolation(gap.From, gap.To.AddDays(1), today, facts.HouseMinNights, rules) is null or { Kind: DayRuleViolationKind.AdvanceTooLong };
    }

    private static CalendarRuleNight NightOf(DateOnly night, DayRulePatch patch, CalendarRuleFacts facts)
    {
        var rule = RuleOf(night, facts);
        var wanted = patch.ApplyTo(rule);
        if (wanted != rule)
            DayRuleRules.EnsureValid(wanted);
        return new CalendarRuleNight(night, StateOf(rule, facts), StateOf(wanted, facts), facts.Taken.Contains(night));
    }

    private static DayRulePatch PatchOf(CalendarRuleMode mode, int? minNights) => mode switch
    {
        CalendarRuleMode.MinNights or CalendarRuleMode.FillGaps => new DayRulePatch(MinNights: FieldPatch<int>.Set(minNights ?? throw new ArgumentException("The minimum stay is missing.", nameof(minNights)))),
        CalendarRuleMode.HouseMinNights => new DayRulePatch(MinNights: FieldPatch<int>.Clear),
        CalendarRuleMode.CloseArrivals => new DayRulePatch(ClosedToArrival: FieldPatch<bool>.Set(true)),
        // The page of the calendar opens a night by clearing what closed it, and so the same change is recorded whoever makes it.
        CalendarRuleMode.OpenArrivals => new DayRulePatch(ClosedToArrival: FieldPatch<bool>.Clear),
        CalendarRuleMode.CloseDepartures => new DayRulePatch(ClosedToDeparture: FieldPatch<bool>.Set(true)),
        _ => new DayRulePatch(ClosedToDeparture: FieldPatch<bool>.Clear),
    };

    private static DayRuleValues RuleOf(DateOnly night, CalendarRuleFacts facts) => facts.Written.TryGetValue(night, out var written) ? written : DayRuleValues.None;

    private static CalendarRuleState StateOf(DayRuleValues rule, CalendarRuleFacts facts) =>
        new(DayRuleDefaults.MinNightsOf(rule, facts.HouseMinNights), rule.ClosedToArrival, rule.ClosedToDeparture);

    private static bool IsFree(DateOnly night, CalendarRuleFacts facts) => !facts.Taken.Contains(night) && !RuleOf(night, facts).ClosedToSale;

    private static IEnumerable<DateOnly> Days(DateOnly from, DateOnly to) => Enumerable.Range(0, Math.Max(0, to.DayNumber - from.DayNumber + 1)).Select(from.AddDays);

    private static string Text(CalendarRuleState state) =>
        string.Create(CultureInfo.InvariantCulture, $"{state.MinNights}{(state.ArrivalsClosed ? "a" : string.Empty)}{(state.DeparturesClosed ? "d" : string.Empty)}");
}
