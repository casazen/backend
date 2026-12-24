using Casazen.Core.Routines.Entities;
using Casazen.Core.Routines.Enums;

namespace Casazen.Core.Routines.Contracts;

public sealed record HostAutomationView(HostAutomation Settings, bool Available);

public sealed record HostAutomationCase(
    Guid SubjectId,
    string Subject,
    string? PropertyName,
    DateOnly? Arrival,
    DateOnly? Departure,
    bool Would,
    DateOnly? On,
    string Code,
    decimal? Amount = null,
    string? Currency = null,
    decimal? Rating = null);

public sealed record HostAutomationRunResult(HostAutomationOutcome Outcome, string Code);

public sealed record HostAutomationProposal(
    Guid RunId,
    HostAutomationKind Kind,
    Guid SubjectId,
    Guid? BookingId,
    Guid? PropertyId,
    bool Recommended,
    string Code,
    IReadOnlyList<string> Reasons,
    string Text,
    decimal? Amount,
    string? Currency,
    DateTime CreatedAt);

public sealed record HostAutomationFollowUp(HostAutomationKind Kind, Guid SubjectId, DateOnly Until);

public sealed record HostAutomationHistoryItem(HostAutomationKind Kind, HostAutomationOutcome Outcome, string Code, string? Subject, string? PropertyName, DateTime At);

public interface IHostAutomationService
{
    Task<IReadOnlyList<HostAutomationView>> ListAsync(Guid orgId, CancellationToken ct = default);

    Task<HostAutomationView> SaveAsync(HostAutomation settings, string userId, CancellationToken ct = default);

    /// <summary>What the settings would have done on past cases. Writes and sends nothing.</summary>
    Task<IReadOnlyList<HostAutomationCase>> PreviewAsync(HostAutomation settings, CancellationToken ct = default);

    /// <param name="send">Sends what «Prepare» left ready; without it the automation follows its own mode.</param>
    Task<HostAutomationRunResult> RunAsync(Guid orgId, HostAutomationKind kind, Guid subjectId, bool send, string userId, CancellationToken ct = default);

    Task<IReadOnlyList<HostAutomationProposal>> ProposalsAsync(Guid orgId, CancellationToken ct = default);

    /// <summary>The work CasaZen is following: the guest or the owner was written to and still has time to answer.</summary>
    Task<IReadOnlyList<HostAutomationFollowUp>> FollowingAsync(Guid orgId, CancellationToken ct = default);

    Task<IReadOnlyList<HostAutomationHistoryItem>> HistoryAsync(Guid orgId, HostAutomationKind kind, CancellationToken ct = default);

    Task<IReadOnlyList<Guid>> ActiveOrgsAsync(CancellationToken ct = default);

    Task<int> RunDueAsync(Guid orgId, CancellationToken ct = default);
}

public static class HostAutomationCodes
{
    public const string Invalid = "host_automation_invalid";
    public const string NotActive = "host_automation_not_active";
    public const string UnknownTarget = "host_automation_unknown_target";
    public const string NeedsAi = "host_automation_needs_ai";

    public const string WouldSend = "would_send";
    public const string AlreadyPaid = "already_paid";
    public const string ChargedAutomatically = "charged_automatically";
    public const string PaymentsNotConnected = "payments_not_connected";
    public const string PaymentUnavailable = "payment_unavailable";
    public const string AskedRecently = "asked_recently";
    public const string NoEmail = "no_email";
    public const string DocumentsComplete = "documents_complete";
    public const string NotApplicable = "not_applicable";
    public const string AlreadyReminded = "already_reminded";
    public const string OwnerNoAccess = "owner_no_access";
    public const string DocumentRenewed = "document_renewed";
    public const string WouldAccept = "would_accept";
    public const string WouldPropose = "would_propose";
    public const string RequestClosed = "request_closed";
    public const string AlreadyDone = "already_done";
    public const string InProgress = "in_progress";
    public const string OutcomeUnknown = "outcome_unknown";
    public const string SendFailed = "send_failed";
    public const string Sent = "sent";
    public const string Prepared = "prepared";
    public const string Accepted = "accepted";
}
