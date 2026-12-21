namespace Casazen.Core.Entities.Enums;

public enum SupplierAvailabilitySource
{
    Manual = 0,

    ICalFeed = 1,
}

public enum SupplierBusyWindowKind
{
    Block = 0,

    ExtraOpening = 1,

    External = 2,
}

/// <summary>
/// Who wrote a <see cref="Casazen.Core.Entities.SupplierBusyWindow"/> (SP-03): the supplier by hand
/// (<c>api/supplier/availability/blocks</c>) or the sync of the supplier's iCal feed (SP-05), which manages only its own
/// windows. The same split as <see cref="SupplierAvailabilitySource"/> for the days. The values are stored: never reorder
/// or renumber, only append.
/// </summary>
public enum SupplierBusyWindowSource
{
    Manual = 0,

    ICalFeed = 1,
}

public enum SupplierCalendarSyncStatus
{
    None = 0,

    Syncing = 1,

    Success = 2,

    Failure = 3,
}

public enum SupplierFreeEventDecision
{
    Pending = 0,

    Available = 1,

    Busy = 2,
}

public enum SupplierTimeOffReason
{
    Vacation = 0,

    Holiday = 1,

    Illness = 2,

    Other = 3,
}
