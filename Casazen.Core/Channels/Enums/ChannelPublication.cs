namespace Casazen.Core.Entities.Enums;

/// <summary>
/// Where the access to a channel in the Octorate panel stands, as the import shows it (E02/F01/US03): the states the wizard names
/// «Da collegare», «In attesa del login», «Verifica in corso», «Da confermare», «Collegato». Stored as its number in
/// <c>OctorateInventoryImportChannels.AccessState</c>; an existing number never changes.
/// </summary>
public enum ChannelAccessState
{
    NotStarted = 1,

    Waiting = 2,

    /// <summary>CasaZen checked at least once and did not see the access yet: it checks again.</summary>
    Verifying = 3,

    NeedsConfirmation = 4,

    Verified = 5,

    Confirmed = 6,

    NotValid = 7,
}

/// <summary>
/// Where the content of a property stands on one channel of the channel manager (NF-27, NF-38, ADR-034): the six states of the life of a
/// publication. Stored as an integer in <c>ListingChannelStates.Status</c>, <b>append only</b>: never renumber a member.
/// </summary>
/// <remarks>
/// A channel manager that takes the content (<see cref="Accepted"/>) has not published it on the channel yet: the move to
/// <see cref="Published"/> or <see cref="ToFix"/> is made only when the status of the process says so, never on the answer of the push.
/// </remarks>
public enum ChannelPublishStatus
{
    Draft = 0,

    Sending = 1,

    Accepted = 2,

    Published = 3,

    ToFix = 4,

    ManagedOnChannel = 5,
}
