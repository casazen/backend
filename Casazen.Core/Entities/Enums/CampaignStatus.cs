namespace Casazen.Core.Entities.Enums;

// Stored as an int: new values are appended with their number, never renumbered.
public enum CampaignStatus
{
    Draft,

    PendingApproval,

    Approved,

    Scheduled,

    Sent,

    Sending = 5,

    Failed = 6,
}
