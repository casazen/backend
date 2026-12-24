namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    /// <summary>The rooms of three days of a house of four rooms in the ROSS1000 month: some rooms taken, none, and the house closed.</summary>
    public static IReadOnlyList<DemoRoss1000DayTemplate> Ross1000Days { get; } =
    [
        new(1, Open: true, OccupiedRooms: 3, AvailableRooms: 4, AvailableBeds: 8, Scenario.ComplianceWorkbench),
        new(2, Open: true, OccupiedRooms: 0, AvailableRooms: 4, AvailableBeds: 8, Scenario.ComplianceWorkbench),
        new(3, Open: false, OccupiedRooms: 0, AvailableRooms: 0, AvailableBeds: 0, Scenario.ComplianceWorkbench),
    ];
}

public sealed record DemoRoss1000DayTemplate(int DayOfMonth, bool Open, int OccupiedRooms, int AvailableRooms, int AvailableBeds, string Scenario);
