using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Calendar.Services;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;

namespace Casazen.Infrastructure.Agents.Tools;

public static class CalendarOutlookToolCodes
{
    public const string PeriodOver = "calendar.outlook_period_over";
}

public sealed record CalendarOutlookInput(DateOnly From, DateOnly To, IReadOnlyList<Guid>? PropertyIds);

/// <param name="Today">Today on the calendar of the house.</param>
internal sealed record OutlookHouse(string Name, DateOnly Today, CalendarDaysProperty Calendar);

public sealed class CalendarOutlookTool(IPropertyDayRuleService days, IPropertyService properties, AppDbContext db, AgentToolReach reach, IRevenueStrategyService strategy, TimeProvider clock)
    : AgentTool<CalendarOutlookInput>
{
    public const string Name = "calendar.outlook";

    // Shared among the houses: ten of them have to fit in what an agent can read of one answer, or the references of the prices would be cut away.
    internal const int MostStretches = 24;

    private const int MostPeriods = 8;

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, "property.read", null,
        """
        {
          "type": "object",
          "properties": {
            "from": { "type": "string", "format": "date", "description": "The first night." },
            "to": { "type": "string", "format": "date", "description": "The last night, included. Up to 92 nights." },
            "propertyIds": { "type": "array", "items": { "type": "string", "format": "uuid" }, "maxItems": 10, "description": "Without it: the first ten houses by name." }
          },
          "required": ["from", "to"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "Occupancy and free nights of a period, house by house. Nights taken, closed and free, occupancy as nights taken out of 100 on sale, and the free stretches with their lowest minimum "
        + "stay and price. «tooShort»: nobody can book it, because it is shorter than its minimum stay; calendar.propose_rules with fillGaps is for those. «goesOn»: longer than what was "
        + "read. Past nights are left out. " + AgentCitations.ByReference)
    {
        Gives = "{from, to, propertiesTotal, houses: [{propertyId, name, nights, taken, closed, free, occupancy?, stretches: [{from, to, nights, minNights, price: {least, most}, tooShort?, goesOn?}], "
                + "moreStretches?, tooShortStretches?}], strategy?: {priority, targetOccupancyPercent?, lastMinuteDays?}, periods?: [{name, from, to, demand: high|low, propertyIds?}], cite}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(CalendarOutlookInput input, AgentToolCall call, CancellationToken ct)
    {
        if (input.To < input.From || !DayRuleRules.IsOnCalendar(input.From) || !DayRuleRules.IsOnCalendar(input.To) || input.To.DayNumber - input.From.DayNumber >= HostCalendarLimits.MaxWindowDays)
            return Refused(AgentReasons.ToolInputInvalid);

        var houses = await reach.OfAsync(call, ct);
        var (asked, total) = await ToolHouses.OfAsync(db, properties, houses, input.PropertyIds, ct);
        var known = asked.Where(house => house.IsActive).ToDictionary(house => house.Id, house => (house.Name, Today: DayRuleRules.TodayOf(house.Timezone, clock.GetUtcNow())));
        if (known.Count == 0)
            return Done(OutputOf(input.From, input.To, 0, []));
        if (known.Values.All(house => input.To < house.Today))
            return Refused(CalendarOutlookToolCodes.PeriodOver);

        // A stretch is judged with the nights around it, so those are read too: more than one read when they do not fit in the window of the calendar.
        var (from, to) = FreeStretchRules.Around(input.From, input.To, known.Values.Min(house => house.Today));
        var read = new Dictionary<Guid, CalendarDaysProperty>();
        for (var start = from; start <= to; start = start.AddDays(HostCalendarLimits.MaxWindowDays))
        {
            var end = start.AddDays(HostCalendarLimits.MaxWindowDays - 1);
            var part = await days.GetDaysAsync(houses.Host, new CalendarDaysQuery(start, end < to ? end : to, [.. known.Keys]), ct);
            foreach (var house in part.Properties)
                read[house.PropertyId] = read.TryGetValue(house.PropertyId, out var before) ? before with { Days = [.. before.Days, .. house.Days] } : house;
        }

        return Done(OutputOf(
            input.From, input.To, input.PropertyIds is { Count: > 0 } ? known.Count : total,
            [.. asked.Where(house => read.ContainsKey(house.Id)).Select(house => new OutlookHouse(house.Name, known[house.Id].Today, read[house.Id]))],
            await strategy.GetLimitsAsync(call.OrgId, ct)));
    }

    internal static object OutputOf(DateOnly from, DateOnly to, int total, IReadOnlyList<OutlookHouse> houses, RevenueLimits? limits = null)
    {
        var known = houses.Select(house => house.Calendar.PropertyId).ToHashSet();
        var periods = limits?.PeriodsTouching(known, from, to) ?? [];
        var most = Math.Max(1, MostStretches / Math.Max(1, houses.Count));
        var counted = houses.Select(house => Counted(house, from, to, most)).ToList();

        // One reference for one amount, and a prefix of its own for each list of amounts: two readings never give the same reference to two prices.
        var amounts = counted.SelectMany(house => house.Shown.SelectMany(stretch => new[] { stretch.Least, stretch.Most })).Distinct(StringComparer.Ordinal).ToList();
        var prefix = LetterCode.Of(string.Join('|', amounts), 4);
        var cite = amounts.Select((amount, index) => (Reference: $"{prefix}.{index + 1}", amount)).ToDictionary(item => item.Reference, item => item.amount, StringComparer.Ordinal);
        var references = cite.ToDictionary(item => item.Value, item => item.Key, StringComparer.Ordinal);

        return new
        {
            from = houses.Count == 0 || houses.Min(house => house.Today) < from ? from : houses.Min(house => house.Today),
            to,
            propertiesTotal = total,
            houses = counted.Select(house => new
            {
                propertyId = house.PropertyId,
                name = house.Name,
                nights = house.Taken + house.Closed + house.Free,
                taken = house.Taken,
                closed = house.Closed,
                free = house.Free,
                occupancy = house.Taken + house.Free > 0 ? (int)Math.Round(100m * house.Taken / (house.Taken + house.Free), MidpointRounding.AwayFromZero) : (int?)null,
                stretches = house.Shown.Select(stretch => new
                {
                    from = stretch.Stretch.From,
                    to = stretch.Stretch.To,
                    nights = stretch.Stretch.Nights,
                    minNights = stretch.MinNights,
                    price = new { least = references[stretch.Least], most = references[stretch.Most] },
                    tooShort = stretch.Stretch.TooShort ? true : (bool?)null,
                    goesOn = stretch.Stretch.IsGap ? (bool?)null : true,
                }).ToList(),
                moreStretches = house.All > house.Shown.Count ? house.All - house.Shown.Count : (int?)null,
                tooShortStretches = house.TooShort > 0 ? house.TooShort : (int?)null,
            }).ToList(),
            strategy = limits is { IsSet: true, Values: var values }
                ? new { priority = values.Priority, targetOccupancyPercent = values.TargetOccupancyPercent, lastMinuteDays = values.LastMinuteDays }
                : null,
            periods = periods.Count > 0 ? periods.OrderBy(period => period.From).Take(MostPeriods).Select(period => RevenueStrategyFacts.PeriodOf(period, known.Contains)).ToList() : null,
            cite,
        };
    }

    private static CountedHouse Counted(OutlookHouse house, DateOnly from, DateOnly to, int most)
    {
        var first = from < house.Today ? house.Today : from;
        var (aroundFrom, aroundTo) = FreeStretchRules.Around(from, to, house.Today);
        var read = house.Calendar.Days.Where(day => day.Date >= aroundFrom && day.Date <= aroundTo).ToList();
        var asked = read.Where(day => day.Date >= first && day.Date <= to).ToList();
        var stretches = FreeStretchRules.Of([.. read.Select(day => new StretchNight(day.Date, IsFree(day), day.MinNights))], house.Today)
            .Where(stretch => stretch.To >= first && stretch.From <= to)
            .ToList();

        // Those nobody can book come first: they are what somebody can do something about.
        var shown = stretches.OrderByDescending(stretch => stretch.TooShort).ThenBy(stretch => stretch.From).Take(most).OrderBy(stretch => stretch.From).Select(stretch =>
        {
            var nights = read.Where(day => day.Date >= stretch.From && day.Date <= stretch.To).ToList();
            return new ShownStretch(stretch, nights.Min(day => day.MinNights), Amount(nights.Min(day => day.PriceCents)), Amount(nights.Max(day => day.PriceCents)));
        }).ToList();
        var taken = asked.Count(day => day.Taken);
        var free = asked.Count(IsFree);
        return new CountedHouse(house.Calendar.PropertyId, house.Name, taken, asked.Count - taken - free, free, shown, stretches.Count, stretches.Count(stretch => stretch.TooShort));

        string Amount(long cents) => AgentAmounts.Format(cents / 100m, house.Calendar.Currency);
    }

    private static bool IsFree(CalendarDay day) => day is { Taken: false, ClosedToSale: false };

    private sealed record ShownStretch(FreeStretch Stretch, int MinNights, string Least, string Most);

    private sealed record CountedHouse(Guid PropertyId, string Name, int Taken, int Closed, int Free, IReadOnlyList<ShownStretch> Shown, int All, int TooShort);
}
