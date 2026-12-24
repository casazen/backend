using Casazen.Core.Suppliers;

namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    /// <summary>A year of one house told by its margin, its unpaid balances and its guests: a plumber above the cleaning, an old balance and a few countries.</summary>
    public static DemoReportYearTemplate ReportYear { get; } = new(
        "villa-lago",
        Revenue: 1200m,
        ChannelCosts: 150m,
        OwnersNet: 640m,
        Costs:
        [
            new(ServiceCategories.Cleaning, new(2026, 6, 4), "Pulizie Lario TEST", 80m),
            new(ServiceCategories.Plumbing, new(2026, 6, 10), "Termo Lario TEST", 210m),
        ],
        Balances: [new(420m, 66), new(180m, 12), new(310m, 0)],
        GuestsByCountry: new Dictionary<string, int> { ["DE"] = 14, ["IT"] = 11, ["CH"] = 6, ["FR"] = 5, ["MT"] = 2, ["PE"] = 1 },
        Scenario.ReportsMoney);
}

public sealed record DemoReportYearTemplate(
    string PropertyKey,
    decimal Revenue,
    decimal ChannelCosts,
    decimal OwnersNet,
    IReadOnlyList<DemoReportCostTemplate> Costs,
    IReadOnlyList<DemoReportBalanceTemplate> Balances,
    IReadOnlyDictionary<string, int> GuestsByCountry,
    string Scenario);

public sealed record DemoReportCostTemplate(string Category, DateOnly Day, string Supplier, decimal Amount);

public sealed record DemoReportBalanceTemplate(decimal Amount, int DaysSinceDeparture);
