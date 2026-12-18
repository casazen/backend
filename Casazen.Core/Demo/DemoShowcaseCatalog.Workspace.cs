namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    public static IReadOnlyList<DemoPropertyGroupTemplate> PropertyGroupExamples { get; } =
    [
        new("Lago TEST", "#1A7F5A", 0, Scenario.PlannerCompactGroups),
        new("Città TEST", "#2F5DA8", 1, Scenario.PlannerCompactGroups),
    ];

    public static IReadOnlyList<DemoPlannerIdentityTemplate> PlannerIdentityExamples { get; } =
    [
        new("villa-lago", "VLG", "Villa Lago", "Lago TEST", Scenario.PlannerCompactGroups),
        new("appartamento-brera", "BRE", "Brera", "Città TEST", Scenario.PlannerCompactGroups),
        new("bilocale-navigli", "NAV", "Navigli", "Città TEST", Scenario.PlannerCompactGroups),
    ];
}

public sealed record DemoPropertyGroupTemplate(string Name, string Color, int SortOrder, string Scenario);

public sealed record DemoPlannerIdentityTemplate(string PropertyKey, string ShortCode, string PlannerName, string GroupName, string Scenario);
