namespace Casazen.Core.Entities.Enums;

/// <summary>
/// One of the four operations of the D6 sequence that CasaZen asks of Octorate for an existing listing (<c>IMPORT_ROOMS</c>,
/// <c>IMPORT_RESERVATIONS</c>, <c>IMPORT_CALENDAR</c>, <c>MARK_CONNECTED</c>). It is also the unit of the per-channel capability flags: an
/// operation not verified on a real property for a channel is not called (E02/F01/US03, <c>Octorate:ExistingInventory:Channels</c>). No
/// member creates, publishes or pushes anything: the import never needs one.
/// </summary>
public enum OctorateD6Operation
{
    ImportRooms = 1,

    ImportReservations = 2,

    ImportCalendar = 3,

    MarkConnected = 4,
}

public enum OctorateSyncOperation
{
    Create = 1,

    Update = 2,

    Cancel = 3,

    Payment = 4,
}

/// <summary>
/// Where the mirror of a CasaZen booking on Octorate stands (<see cref="OctorateBookingSync.State"/>, E08/F01/US01/T01, ADR-031). Stored as
/// its number and append-only: a number never changes and is never reused. A booking whose property is not mirrored on Octorate has no
/// sync row at all: the absence of the row means "not mirrored", never one of these states.
/// </summary>
public enum OctorateSyncState
{
    Pending = 1,

    Synced = 2,

    Failed = 3,

    /// <summary>Octorate refused the operation because of its own data (the dates are taken, the reservation changed there).</summary>
    Conflict = 4,

    NotAllowedByChannel = 5,
}
