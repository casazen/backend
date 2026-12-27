using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Enums;

namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    public static DemoRevenueStrategyTemplate RevenueStrategyExample { get; } = new(
        "strategia-ricavi",
        new RevenueStrategyValues(RevenuePriority.Balanced, 70, 7, 20, 30, 1, 7),
        [
            new("villa-lago", 120m, 320m),
            new("casa-trastevere", 110m, 260m),
            // Its base price is under the minimum: the page warns and saves it anyway.
            new("appartamento-brera", 150m, null),
            new("casa-borgo-prova", 70m, null),
        ],
        [
            new("sagra-san-giovanni", "Sagra di San Giovanni TEST", 6, 20, 6, 24, RevenueDemand.High, ["villa-lago", "casa-trastevere", "casa-borgo-prova"]),
            new("alta-stagione", "Alta stagione (TEST)", 7, 1, 8, 31, RevenueDemand.High, null),
            new("novembre", "Novembre (TEST)", 11, 3, 11, 30, RevenueDemand.Low, null),
        ],
        Scenario.RevenueStrategy);
}

public sealed record DemoRevenueStrategyTemplate(
    string Key,
    RevenueStrategyValues Values,
    IReadOnlyList<DemoRevenueLimit> Limits,
    IReadOnlyList<DemoRevenuePeriod> Periods,
    string Scenario);

public sealed record DemoRevenueLimit(string PropertyKey, decimal? PriceFloor, decimal? PriceCeiling);

public sealed record DemoRevenuePeriod(
    string Key, string Name, int FromMonth, int FromDay, int ToMonth, int ToDay, RevenueDemand Demand, IReadOnlyList<string>? PropertyKeys)
{
    // The next time the period comes round, or this time while it lasts: a demo reset in autumn would otherwise show a summer already gone.
    public (DateOnly From, DateOnly To) NextFrom(DateOnly today)
    {
        var year = new DateOnly(today.Year, ToMonth, ToDay) < today ? today.Year + 1 : today.Year;
        return (new DateOnly(year, FromMonth, FromDay), new DateOnly(year, ToMonth, ToDay));
    }
}
