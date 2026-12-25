using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Entities;
using Casazen.Core.Services;

namespace Casazen.Core.Notifications.Services;

// «Da fare» of the bell: the events that wait for the reader to answer, decide, send or fix something. The others only tell what happened.
public static class InAppNotificationToDo
{
    public const int MaxDays = InAppNotificationLimits.RetentionDays;

    public static IReadOnlyList<string> Types { get; } =
    [
        PushTypes.ServiceRequestCreated,
        PushTypes.ServiceRequestReplyReminder,
        PushTypes.ServiceRequestTimeProposed,
        PushTypes.ServiceRequestQuoteSent,
        PushTypes.ServiceRequestBackupInvited,
        PushTypes.ServiceRequestBackupActive,
        PushTypes.ServiceDisputeOpened,
        PushTypes.GuestExtraRequested,
        PushTypes.GuestExtraReminder,
        PushTypes.CheckinIdentityToVerify,
        PushTypes.CheckinIncomplete48h,
        PushTypes.GuestMessage,
        PushTypes.OtaMessage,
        PushTypes.ApprovalQueueItem,
        PushTypes.GuestDataMissing,
        PushTypes.AlloggiatiDeadline,
        PushTypes.AlloggiatiOverdue,
        PushTypes.AlloggiatiFailed,
        PushTypes.CheckoutReminder,
        PushTypes.ReceiptMissing,
        PushTypes.ShortStayAtRisk,
        PushTypes.OverThirtyNights,
        PushTypes.IstatDeadline,
        PushTypes.TouristTaxDeadline,
        PushTypes.ConnectionInactive,
        PushTypes.OtaStayReview,
        PushTypes.VerificationRequired,
        PushTypes.AssistRequested,
        PushTypes.AssistReopened,
        PushTypes.FiscalDocumentSdiRejected,
        PushTypes.CheckInLinkFailed,
        PushTypes.OtaReviewReceived,
        PushTypes.OtaReviewActionFailed,
        PushTypes.ScheduledMessageIssue,
        PushTypes.TicinoNotificationDue,
        PushTypes.TicinoNotificationOverdue,
        PushTypes.SwissNotificationDue,
        PushTypes.SwissNotificationOverdue,
        PushTypes.OwnerLoginFailed,
        PushTypes.OwnerF24Deadline,
        PushTypes.OwnerF24Overdue,
        PushTypes.OwnerCuDeadline,
        PushTypes.OwnerCuOverdue,
        PushTypes.OwnerCloseReminder,
        PushTypes.CampaignFailed,
        PushTypes.SocialPostFailed,
        AgentNotificationTypes.Question,
        AgentNotificationTypes.HandedOver,
        PortalNotificationTypes.AccessNeeded,
        PortalNotificationTypes.Stopped,
    ];

    private static readonly HashSet<string> TypeSet = new(Types, StringComparer.Ordinal);

    public static bool IsToDo(string? type) => type is not null && TypeSet.Contains(type);

    public static bool IsValidDays(int? days) => days is null or (>= 1 and <= MaxDays);
}
