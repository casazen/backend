namespace Casazen.Core.Entities.Enums;

/// <summary>
/// Where an import of existing OTA inventory stands (D6, E02/F01/US03), for a batch and for each of its channels. Stored as its number in
/// <c>OctorateInventoryImportBatches.Status</c> and <c>OctorateInventoryImportChannels.Status</c>: every member has an explicit value and an
/// existing number never changes. The first seven are the steps in the order they run (the batch shows the earliest one a channel still has
/// to go through); the last three end or stop a channel.
/// </summary>
public enum OctorateInventoryImportStatus
{
    Draft = 1,

    AwaitingChannelAccess = 2,

    ImportingRooms = 3,

    AwaitingMapping = 4,

    ImportingReservations = 5,

    ImportingCalendar = 6,

    MarkingConnected = 7,

    Completed = 8,

    Failed = 9,

    NeedsAttention = 10,
}

/// <summary>
/// Where the listings of a property are today, as the person declared it at the first question of the connect wizard (section 9.1 of the
/// source requirements, D6, E02/F01/US03). Stored as its number in <c>OctorateInventoryIntents.Scenario</c>: every member has an explicit
/// value and an existing number never changes. Only <see cref="NewInventory"/> may lead to the creation of a listing on Octorate or on an
/// OTA, and only when the person chose it explicitly: it is never inferred from a missing mapping or from missing data.
/// </summary>
public enum OctorateInventoryScenario
{
    OnOctorate = 1,

    OnOtas = 2,

    NewInventory = 3,
}

public static class OctorateInventoryScenarioCodes
{
    public const string OnOctorate = "onOctorate";
    public const string OnOtas = "onOtas";
    public const string NewInventory = "newInventory";

    public static string CodeOf(OctorateInventoryScenario scenario) => scenario switch
    {
        OctorateInventoryScenario.OnOctorate => OnOctorate,
        OctorateInventoryScenario.OnOtas => OnOtas,
        OctorateInventoryScenario.NewInventory => NewInventory,
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Not an inventory scenario."),
    };

    public static bool TryParse(string? code, out OctorateInventoryScenario scenario)
    {
        var trimmed = code?.Trim();
        if (string.Equals(trimmed, OnOctorate, StringComparison.OrdinalIgnoreCase))
        {
            scenario = OctorateInventoryScenario.OnOctorate;
            return true;
        }

        if (string.Equals(trimmed, OnOtas, StringComparison.OrdinalIgnoreCase))
        {
            scenario = OctorateInventoryScenario.OnOtas;
            return true;
        }

        if (string.Equals(trimmed, NewInventory, StringComparison.OrdinalIgnoreCase))
        {
            scenario = OctorateInventoryScenario.NewInventory;
            return true;
        }

        scenario = default;
        return false;
    }
}

public enum OctorateInventoryScopeKind
{
    AllInventory = 1,

    Properties = 2,

    Group = 3,
}
