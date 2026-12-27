using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Enums;
using Casazen.Core.Pricing.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;

namespace Casazen.Infrastructure.Agents.Tools;

/// <summary>What the tools about prices and the calendar say of the revenue strategy.</summary>
internal static class RevenueStrategyFacts
{
    private const int MostNames = 5;

    public static int? Count(IEnumerable<RevenueHold> nights, RevenueHold hold) => nights.Count(night => night == hold) is > 0 and var count ? count : null;

    // The name of a period is a text of the host: an address or a phone number written there stays out.
    public static List<string> Named(IReadOnlyList<string> periods) => [.. periods.Take(MostNames).Select(PiiScrubber.Scrub)];

    public static void AddTo(Dictionary<string, string> facts, IReadOnlyCollection<RevenueHold> nights, IReadOnlyList<string> periods)
    {
        if (Count(nights, RevenueHold.Limited) is { } limited)
            facts["limitedNights"] = limited.ToString(CultureInfo.InvariantCulture);
        if (Count(nights, RevenueHold.LeftOut) is not { } leftOut)
            return;

        facts[periods.Count > 0 ? "leftOutNights" : "gapNights"] = leftOut.ToString(CultureInfo.InvariantCulture);
        if (periods.Count > 0)
            facts["leftOutFor"] = string.Join(", ", periods.Count > MostNames ? periods.Take(MostNames).Append($"+{periods.Count - MostNames}") : periods);
    }

    /// <param name="shown">The houses a period may name: never one out of the reach of who asks.</param>
    public static object PeriodOf(RevenuePeriodView period, Func<Guid, bool> shown) => new
    {
        name = PiiScrubber.Scrub(period.Name),
        from = period.From,
        to = period.To,
        demand = period.Demand,
        propertyIds = period.PropertyIds?.Where(shown).Take(ToolHouses.Most).ToList(),
    };
}

public sealed record RevenueStrategyInput(IReadOnlyList<Guid>? PropertyIds, DateOnly? From, DateOnly? To);

public sealed class RevenueStrategyTool(IRevenueStrategyService strategy, IPropertyService properties, AppDbContext db, AgentToolReach reach, TimeProvider clock) : AgentTool<RevenueStrategyInput>
{
    public const string Name = "revenue.strategy";

    private const int DaysAhead = 184;

    private const int MostPeriods = 20;

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, "property.read", FeatureFlags.RevenueStrategy,
        """
        {
          "type": "object",
          "properties": {
            "propertyIds": { "type": "array", "items": { "type": "string", "format": "uuid" }, "maxItems": 10 },
            "from": { "type": "string", "format": "date", "description": "Without it: today." },
            "to": { "type": "string", "format": "date", "description": "Without it: 184 days later." }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "How the host wants to sell: priority, target occupancy, limits of prices and minimum stay, periods of high or low demand. The proposals of prices and of calendar rules already keep to it, the stay discounts do not. " + AgentCitations.ByReference)
    {
        Gives = "{set, priority?: fill|balanced|price, targetOccupancyPercent?, lastMinuteDays?, maxDropPercent?, maxRaisePercent?, minNights?: {atLeast?, atMost?}, "
                + "houses?: [{propertyId, priceFloor?, priceCeiling?}], periods?: [{name, from, to, demand: high|low, propertyIds?}], morePeriods?, cite?}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(RevenueStrategyInput input, AgentToolCall call, CancellationToken ct)
    {
        var from = input.From ?? RomeCalendar.DateInRome(clock.GetUtcNow().UtcDateTime);
        if (!DayRuleRules.IsOnCalendar(from))
            return Refused(AgentReasons.ToolInputInvalid);
        var to = input.To ?? from.AddDays(DaysAhead);
        if (to < from)
            return Refused(AgentReasons.ToolInputInvalid);

        var houses = await reach.OfAsync(call, ct);
        var (shown, _) = await ToolHouses.OfAsync(db, properties, houses, input.PropertyIds, ct);
        var limits = await strategy.GetLimitsAsync(call.OrgId, ct);
        return Done(OutputOf(limits, [.. shown.Select(house => (house.Id, house.Currency))], from, to, await ReachedAsync(houses, input.PropertyIds)));
    }

    // The periods name houses: somebody who sees only some of them never reads the others, and an archived one, which every other tool refuses, is not handed on.
    private async Task<Func<Guid, bool>> ReachedAsync(HouseScope houses, IReadOnlyList<Guid>? asked)
    {
        if (asked is { Count: > 0 })
            return asked.Contains;

        var seen = (await properties.GetPropertiesAsync(houses.Host, RentalMode.Short)).Where(house => house.ArchivedAt is null).Select(house => house.Id).ToHashSet();
        return id => seen.Contains(id) && houses.Contains(id);
    }

    internal static object OutputOf(RevenueLimits limits, IReadOnlyList<(Guid Id, string Currency)> houses, DateOnly from, DateOnly to, Func<Guid, bool> reached)
    {
        if (!limits.IsSet)
            return new { set = false };

        var limited = houses.Select(house => (house.Currency, Limit: limits.HouseLimitOf(house.Id))).Where(house => house.Limit is not { PriceFloor: null, PriceCeiling: null }).ToList();
        var amounts = limited.SelectMany(house => new[] { house.Limit.PriceFloor, house.Limit.PriceCeiling }.OfType<decimal>().Select(price => AgentAmounts.Format(price, house.Currency)))
            .Distinct(StringComparer.Ordinal).ToList();
        var prefix = LetterCode.Of(string.Join('|', amounts), 4);
        string? Cited(decimal? price, string currency) => price is { } amount ? $"{prefix}.{amounts.IndexOf(AgentAmounts.Format(amount, currency)) + 1}" : null;

        var periods = limits.Periods.Where(period => period.From <= to && period.To >= from && (period.PropertyIds is null || period.PropertyIds.Any(reached))).OrderBy(period => period.From).ToList();
        var values = limits.Values;
        return new
        {
            set = true,
            priority = values.Priority,
            targetOccupancyPercent = values.TargetOccupancyPercent,
            lastMinuteDays = values.LastMinuteDays,
            maxDropPercent = values.MaxDropPercent,
            maxRaisePercent = values.MaxRaisePercent,
            minNights = values is { MinNightsAtLeast: null, MinNightsAtMost: null } ? null : new { atLeast = values.MinNightsAtLeast, atMost = values.MinNightsAtMost },
            houses = limited.Select(house => new
            {
                propertyId = house.Limit.PropertyId,
                priceFloor = Cited(house.Limit.PriceFloor, house.Currency),
                priceCeiling = Cited(house.Limit.PriceCeiling, house.Currency),
            }).ToList(),
            periods = periods.Take(MostPeriods).Select(period => RevenueStrategyFacts.PeriodOf(period, reached)).ToList(),
            morePeriods = periods.Count > MostPeriods ? periods.Count - MostPeriods : (int?)null,
            cite = amounts.Count > 0 ? amounts.Select((amount, index) => (Reference: $"{prefix}.{index + 1}", amount)).ToDictionary(item => item.Reference, item => item.amount, StringComparer.Ordinal) : null,
        };
    }
}
