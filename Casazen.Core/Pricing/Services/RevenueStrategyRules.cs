using Casazen.Core.Exceptions;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Entities;
using Casazen.Core.Services;

namespace Casazen.Core.Pricing.Services;

public static class RevenueStrategyErrors
{
    public const string OutOfRange = "revenue_strategy_out_of_range";

    public const string MinNightsReversed = "revenue_strategy_min_nights_reversed";

    public const string FloorOverCeiling = "revenue_strategy_floor_over_ceiling";

    public const string PeriodNameMissing = "revenue_period_name_missing";

    public const string PeriodNameTooLong = "revenue_period_name_too_long";

    public const string PeriodReversed = "revenue_period_reversed";

    public const string PeriodTooLong = "revenue_period_too_long";

    public const string PeriodHousesMissing = "revenue_period_houses_missing";

    public const string TooManyPeriods = "revenue_period_too_many";

    public const string PeriodNotFound = "revenue_period_not_found";
}

public static class RevenueStrategyRules
{
    public static void EnsureValues(RevenueStrategyValues values)
    {
        ArgumentNullException.ThrowIfNull(values);

        EnsureWithin(values.TargetOccupancyPercent, OrgRevenueStrategy.TargetOccupancyLowest, OrgRevenueStrategy.TargetOccupancyHighest, "targetOccupancyPercent");
        EnsureWithin(values.LastMinuteDays, OrgRevenueStrategy.LastMinuteDaysLowest, OrgRevenueStrategy.LastMinuteDaysHighest, "lastMinuteDays");
        EnsureWithin(values.MaxDropPercent, OrgRevenueStrategy.MaxDropLowest, OrgRevenueStrategy.MaxDropHighest, "maxDropPercent");
        EnsureWithin(values.MaxRaisePercent, OrgRevenueStrategy.MaxRaiseLowest, OrgRevenueStrategy.MaxRaiseHighest, "maxRaisePercent");
        EnsureWithin(values.MinNightsAtLeast, OrgRevenueStrategy.MinNightsLowest, OrgRevenueStrategy.MinNightsHighest, "minNightsAtLeast");
        EnsureWithin(values.MinNightsAtMost, OrgRevenueStrategy.MinNightsLowest, OrgRevenueStrategy.MinNightsHighest, "minNightsAtMost");
        if (values.MinNightsAtLeast > values.MinNightsAtMost)
            throw Problem(RevenueStrategyErrors.MinNightsReversed, "RevenueMinNightsReversed", "minNightsAtLeast");
    }

    public static RevenueHouseLimit Normalize(RevenueHouseLimit limit)
    {
        ArgumentNullException.ThrowIfNull(limit);

        var inCents = limit with { PriceFloor = ToCents(limit.PriceFloor), PriceCeiling = ToCents(limit.PriceCeiling) };
        EnsureWithin(inCents.PriceFloor, PropertyRevenueLimit.PriceLowest, PropertyRevenueLimit.PriceHighest, "priceFloor", limit.PropertyId);
        EnsureWithin(inCents.PriceCeiling, PropertyRevenueLimit.PriceLowest, PropertyRevenueLimit.PriceHighest, "priceCeiling", limit.PropertyId);
        return inCents.PriceFloor > inCents.PriceCeiling
            ? throw Problem(RevenueStrategyErrors.FloorOverCeiling, "RevenueFloorOverCeiling", "priceFloor", limit.PropertyId)
            : inCents;
    }

    public static RevenuePeriodInput Normalize(RevenuePeriodInput period)
    {
        ArgumentNullException.ThrowIfNull(period);

        var name = period.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
            throw Problem(RevenueStrategyErrors.PeriodNameMissing, "RevenuePeriodNameMissing", "name");
        if (name.Length > RevenuePeriod.NameMaxLength)
            throw Problem(RevenueStrategyErrors.PeriodNameTooLong, "RevenuePeriodNameTooLong", "name", args: RevenuePeriod.NameMaxLength);
        EnsureOnCalendar(period.From, "from");
        EnsureOnCalendar(period.To, "to");
        if (period.To < period.From)
            throw Problem(RevenueStrategyErrors.PeriodReversed, "RevenuePeriodReversed", "to");
        if (period.To.DayNumber - period.From.DayNumber >= RevenuePeriod.MaxDays)
            throw Problem(RevenueStrategyErrors.PeriodTooLong, "RevenuePeriodTooLong", "to", args: RevenuePeriod.MaxDays);
        if (period.PropertyIds is { Count: 0 })
            throw Problem(RevenueStrategyErrors.PeriodHousesMissing, "RevenuePeriodHousesMissing", "propertyIds");

        return period with { Name = name, PropertyIds = period.PropertyIds?.Distinct().ToList() };
    }

    public static void EnsureRoomForPeriod(int stored)
    {
        if (stored >= RevenuePeriod.MaxPerOrg)
            throw new DomainRuleException(RevenueStrategyErrors.TooManyPeriods, "RevenuePeriodTooMany", RevenuePeriod.MaxPerOrg);
    }

    private static decimal? ToCents(decimal? price) => price is { } value ? DayRuleRules.RoundPrice(value) : null;

    private static void EnsureOnCalendar(DateOnly day, string field)
    {
        if (!DayRuleRules.IsOnCalendar(day))
            throw Problem(RevenueStrategyErrors.OutOfRange, "RevenueValueOutOfRange", field, args: [DayRuleLimits.FirstYear, DayRuleLimits.LastYear]);
    }

    private static void EnsureWithin(decimal? value, decimal lowest, decimal highest, string field, Guid? propertyId = null)
    {
        if (value < lowest || value > highest)
            throw Problem(RevenueStrategyErrors.OutOfRange, "RevenueValueOutOfRange", field, propertyId, lowest, highest);
    }

    private static DomainRuleException Problem(string code, string messageKey, string field, Guid? propertyId = null, params object[] args)
    {
        var facts = new Dictionary<string, object?> { ["field"] = field };
        if (propertyId is { } house)
            facts["propertyId"] = house;
        return new DomainRuleException(code, messageKey, args) { Extensions = facts };
    }
}
