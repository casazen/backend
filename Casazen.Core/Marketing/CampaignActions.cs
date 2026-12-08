using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Marketing;

// The server decides what a campaign allows in its state: the viewer draws only these buttons, and every endpoint checks the same state again.
public static class CampaignActions
{
    public const string Edit = "edit";
    public const string Submit = "submit";
    public const string Approve = "approve";
    public const string Withdraw = "withdraw";
    public const string Schedule = "schedule";
    public const string SendNow = "sendNow";
    public const string Reschedule = "reschedule";
    public const string Unschedule = "unschedule";
    public const string Retry = "retry";
    public const string Duplicate = "duplicate";
    public const string Delete = "delete";
    public const string Test = "test";

    public static IReadOnlyList<string> For(CampaignStatus status, bool hasDeliveries, bool pendingItem, bool canDecide) => status switch
    {
        CampaignStatus.Draft => [Edit, Submit, Test, Duplicate, Delete],
        CampaignStatus.PendingApproval => pendingItem
            ? (canDecide ? [Approve, Edit, Withdraw, Test, Duplicate] : [Edit, Withdraw, Test, Duplicate])
            : [Withdraw, Test, Duplicate],
        CampaignStatus.Approved => hasDeliveries
            ? [SendNow, Schedule, Edit, Test, Duplicate]
            : [SendNow, Schedule, Edit, Test, Duplicate, Delete],
        CampaignStatus.Scheduled => [Reschedule, Unschedule, Test, Duplicate],
        CampaignStatus.Sending => [],
        CampaignStatus.Sent => [Duplicate, Test],
        CampaignStatus.Failed => hasDeliveries ? [Retry, Duplicate, Test] : [Retry, Duplicate, Test, Delete],
        _ => [],
    };

    public static bool Allows(CampaignStatus status, string action, bool hasDeliveries = false, bool pendingItem = true, bool canDecide = true) =>
        For(status, hasDeliveries, pendingItem, canDecide).Contains(action);
}

// The reason a send ended Failed, stored in Campaign.LastError and translated by the clients.
public static class CampaignSendErrors
{
    public const string NoRecipients = "campaign_no_recipients";
    public const string CrmUnavailable = "crm_unavailable";
    public const string SendFailed = "campaign_send_failed";
}
