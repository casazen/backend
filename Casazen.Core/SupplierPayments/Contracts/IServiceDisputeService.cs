using Casazen.Core.Entities.Enums;
using Casazen.Core.ServiceRequests;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Enums;
using Casazen.Core.Suppliers;

namespace Casazen.Core.Services;

/// <summary>A payer's complaint about a job paid through CasaZen ("Segnala un problema"), or the no-show CasaZen opens itself.</summary>
/// <param name="ServiceRequestId">The request. The caller proved who it is: the showcase customer by code and e-mail, the host by owning the request.</param>
/// <param name="OpenedBy">The customer of a showcase, the host, or CasaZen (the job).</param>
/// <param name="Reason">What is wrong.</param>
/// <param name="Text">What the payer wrote: at most <see cref="ServiceDisputeLimits.TextMaxLength"/> characters, required for <see cref="ServiceDisputeReason.Other"/>.</param>
/// <param name="ActorOrgId">The host org that complains (<see cref="ServiceDisputeOpener.Host"/>): it must be the payer of the payment.</param>
/// <param name="ActorUserId">The host member who complains; kept with the dispute.</param>
public sealed record OpenServiceDisputeRequest(
    Guid ServiceRequestId,
    ServiceDisputeOpener OpenedBy,
    ServiceDisputeReason Reason,
    string? Text,
    Guid? ActorOrgId = null,
    string? ActorUserId = null,
    ServiceDisputeAsk? Ask = null);

/// <summary>The decision of an admin about a dispute.</summary>
/// <param name="Outcome"><c>for_supplier</c> (the complaint is unfounded: the supplier is paid) or <c>for_customer</c> (the supplier was at fault).</param>
/// <param name="RefundCents">For the customer: what to give back, in cents, 1 to the supplier's part that is left; empty means all of it. Not allowed for the supplier.</param>
/// <param name="Note">The admin's internal note; never shown to the parties.</param>
public sealed record ResolveServiceDisputeRequest(string? Outcome, int? RefundCents, string? Note);

public sealed record AdminServiceDisputeQuery(
    ServiceDisputeStatus? Status,
    Guid? SupplierOrgId,
    bool OpenOnly,
    int Page,
    int PageSize,
    AdminServiceDisputeView View = AdminServiceDisputeView.All);

public enum AdminServiceDisputeView
{
    All = 0,

    ToDecide = 1,

    Ai = 2,

    AwaitingSupplier = 3,
}

public sealed record AdminServiceDisputeCounts(int ToDecide, int Ai, int All, int AwaitingSupplier = 0);

public sealed record ServiceDisputeAiView(
    ServiceDisputeStatus? Outcome,
    int? RefundCents,
    int? Confidence,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<string> Read,
    ServiceDisputeAiHold? Hold,
    DateTime? AssessedAt,
    DateTime? AppliesAt,
    bool DecidedByAi,
    DateTime? HumanReviewRequestedAt,
    ServiceDisputeParty? HumanReviewRequestedBy,
    DateTime? ReviewDueAt = null,
    IReadOnlyList<string>? ReasonsEn = null);

public sealed record ServiceDisputeWorkProof(
    string? ProofKind,
    IReadOnlyList<WorkChecklistEntry> Checklist,
    IReadOnlyList<ServiceRequestPhoto> Photos,
    string? CompletionNotes,
    DateTime? StartedAt,
    DateTime? CompletedAt);

/// <summary>What the payer (the showcase customer, the host) reads of its complaint: its own words, the state, the decision. Never the supplier's words nor the admin's note.</summary>
/// <param name="Id">The dispute.</param>
/// <param name="Status">Where it stands.</param>
/// <param name="Reason">What the payer said was wrong.</param>
/// <param name="OpenedBy">Who opened it (CasaZen itself for a no-show).</param>
/// <param name="NoShow">The supplier never marked the work completed.</param>
/// <param name="Text">The payer's own words.</param>
/// <param name="OpenedAt">When it was opened.</param>
/// <param name="SupplierReplyDueAt">When the supplier's time to reply ends.</param>
/// <param name="SupplierReplied">The supplier replied (what it wrote is not shown to the payer).</param>
/// <param name="ResolvedAt">When it was decided or withdrawn.</param>
/// <param name="RefundCents">What the payer gets back, when decided for the customer.</param>
/// <param name="Settled">The refund that was decided has been made.</param>
public sealed record ServiceDisputePayerView(
    Guid Id,
    ServiceDisputeStatus Status,
    ServiceDisputeReason Reason,
    ServiceDisputeOpener OpenedBy,
    bool NoShow,
    string? Text,
    DateTime OpenedAt,
    DateTime SupplierReplyDueAt,
    bool SupplierReplied,
    DateTime? ResolvedAt,
    int? RefundCents,
    bool Settled,
    ServiceDisputeAsk? Ask = null,
    ServiceDisputeSupplierOffer SupplierOffer = ServiceDisputeSupplierOffer.None,
    string? SupplierReply = null,
    IReadOnlyList<ServiceDisputePhoto>? Photos = null,
    bool CanAddPhotos = false,
    ServiceDisputeAiView? Ai = null,
    bool CanRequestHumanReview = false,
    ServiceDisputeRedoAnswer RedoAnswer = ServiceDisputeRedoAnswer.None,
    DateTime? RedoAnsweredAt = null,
    bool CanAnswerRedo = false,
    string Currency = "EUR")
{
    public DateTime? SupplierRepliedAt { get; init; }

    /// <summary>When CasaZen decides by itself, for the payer, if nobody has: only while the dispute is open.</summary>
    public DateTime? DecideBy { get; init; }
}

/// <summary>What the supplier reads of a complaint against it: the payer's words, its own reply, the state and the decision. Never the admin's note.</summary>
/// <param name="Id">The dispute.</param>
/// <param name="ServiceRequestId">The request.</param>
/// <param name="Status">Where it stands.</param>
/// <param name="Reason">What the payer said was wrong.</param>
/// <param name="OpenedBy">Who opened it.</param>
/// <param name="NoShow">The supplier never marked the work completed.</param>
/// <param name="CustomerText">The payer's words.</param>
/// <param name="OpenedAt">When it was opened.</param>
/// <param name="ReplyDueAt">When the supplier's time to reply ends.</param>
/// <param name="Reply">The supplier's reply.</param>
/// <param name="RepliedAt">When it replied.</param>
/// <param name="CanReply">It can still reply (the dispute is open and it has not replied).</param>
/// <param name="ResolvedAt">When it was decided or withdrawn.</param>
/// <param name="RefundCents">What the payer got back, when decided for the customer (the supplier loses it).</param>
public sealed record ServiceDisputeSupplierView(
    Guid Id,
    Guid ServiceRequestId,
    ServiceDisputeStatus Status,
    ServiceDisputeReason Reason,
    ServiceDisputeOpener OpenedBy,
    bool NoShow,
    string? CustomerText,
    DateTime OpenedAt,
    DateTime ReplyDueAt,
    string? Reply,
    DateTime? RepliedAt,
    bool CanReply,
    DateTime? ResolvedAt,
    int? RefundCents,
    ServiceDisputeAsk? Ask = null,
    ServiceDisputeSupplierOffer SupplierOffer = ServiceDisputeSupplierOffer.None,
    IReadOnlyList<ServiceDisputePhoto>? Photos = null,
    bool CanAddPhotos = false,
    ServiceDisputeAiView? Ai = null,
    bool CanRequestHumanReview = false,
    ServiceDisputeRedoAnswer RedoAnswer = ServiceDisputeRedoAnswer.None,
    DateTime? RedoAnsweredAt = null,
    string Currency = "EUR");

public sealed record ServiceDisputeBadge(ServiceDisputeStatus Status, DateTime SupplierReplyDueAt, ServiceDisputeRedoAnswer RedoAnswer, DateTime? AiAppliesAt)
{
    public ServiceDisputeReason? Reason { get; init; }
}

/// <summary>
/// What the host reads of the payment of its request: what it paid, CasaZen's guarantee in it, when the money goes to the supplier and whether it can still
/// say "all fine" or report a problem (decision of the product owner, 2026-12-04).
/// </summary>
/// <param name="GuaranteeCents">CasaZen's guarantee included in <paramref name="AmountCents"/>; 0 when the payment has none.</param>
/// <param name="ReleaseAt">When the money held by CasaZen goes to the supplier if nobody says anything; null until the work is completed and paid.</param>
public sealed record ServicePaymentHostView(
    ServicePaymentStatus Status,
    bool HeldByCasaZen,
    bool Guaranteed,
    int AmountCents,
    int GuaranteeCents,
    int RefundedCents,
    DateTime? ReleaseAt,
    bool CanConfirmOk,
    bool CanReportProblem,
    string Currency = "EUR",
    HostStripeHistory? StripeHistory = null);

public sealed record HostStripeHistory(
    DateTime? PaidAt, string? PaymentIntentId, string? ChargeId,
    HostServiceDocument? Invoice, IReadOnlyList<HostStripeRefund> Refunds, HostGuaranteeCorrection? GuaranteeCorrection = null,
    HostStripeTransfer? Transfer = null)
{
    public DateTime? AuthorizedAt { get; init; }
}

public sealed record HostStripeTransfer(string TransferId, int AmountCents, DateTime At);

public sealed record HostGuaranteeCorrection(
    HostServiceDocument Invoice, int AmountCents, string Status, DateTime? PaidAt, string? PaymentIntentId, string? ChargeId);

public sealed record HostStripeRefund(
    string? RefundId, int AmountCents, string Status, DateTime At, HostServiceDocument? CreditNote);

public sealed record HostServiceDocument(string Reference, string? Number, DateTime? IssuedAt);

public sealed record AdminServiceDisputeSummary(
    Guid Id,
    Guid ServiceRequestId,
    Guid ServiceRequestPaymentId,
    Guid SupplierOrgId,
    string SupplierName,
    ServiceDisputeStatus Status,
    ServiceDisputeReason Reason,
    ServiceDisputeOpener OpenedBy,
    bool NoShow,
    DateTime OpenedAt,
    DateTime SupplierReplyDueAt,
    DateTime? SupplierRepliedAt,
    DateTime? DecisionDueAt,
    bool Overdue,
    DateTime? ResolvedAt,
    int AmountCents,
    int NetCents,
    int RefundedCents,
    int RefundableCents,
    int? DecidedRefundCents,
    bool Settled,
    bool Guaranteed = false,
    ServiceDisputeAsk? Ask = null,
    ServiceDisputeAiView? Ai = null,
    string? PropertyName = null,
    ServicePayerKind PayerKind = ServicePayerKind.Host,
    string? PayerName = null,
    string Currency = "EUR",
    Guid? PropertyId = null,
    string? Location = null)
{
    /// <summary>When the money goes back by itself if nobody has decided.</summary>
    public DateTime? AutoRefundAt { get; init; }
    public string? RequestNumber { get; init; }
    public string? ServiceName { get; init; }
    public string? Category { get; init; }
}

/// <summary>One dispute for the admin who decides it: everything, the words of both parties and its own note included.</summary>
/// <param name="Summary">The line of the list.</param>
/// <param name="PaymentStatus">The status of the payment (<see cref="ServicePaymentStatus.Disputed"/> while the money is stopped).</param>
/// <param name="CommissionCents">The commission CasaZen keeps in any case.</param>
/// <param name="ServiceName">The service, as the request names it.</param>
/// <param name="RequestStatus">Where the request is.</param>
/// <param name="ScheduledEndUtc">When the time agreed for the work ends.</param>
/// <param name="CustomerText">The payer's words.</param>
/// <param name="SupplierReply">The supplier's reply.</param>
/// <param name="AdminNote">The note of the admin who decided.</param>
/// <param name="ResolvedByUserId">The admin who decided.</param>
/// <param name="ScheduledStartUtc">The agreed appointment, separate from the scheduled end.</param>
public sealed record AdminServiceDisputeDetail(
    AdminServiceDisputeSummary Summary,
    ServicePaymentStatus PaymentStatus,
    int CommissionCents,
    string ServiceName,
    ServiceRequestStatus RequestStatus,
    DateTime? ScheduledEndUtc,
    string? CustomerText,
    string? SupplierReply,
    string? AdminNote,
    string? ResolvedByUserId,
    string? Category = null,
    ServiceDisputeSupplierOffer SupplierOffer = ServiceDisputeSupplierOffer.None,
    IReadOnlyList<ServiceDisputePhoto>? Photos = null,
    ServiceDisputeWorkProof? WorkProof = null,
    ServiceDisputeRedoAnswer RedoAnswer = ServiceDisputeRedoAnswer.None,
    DateTime? RedoAnsweredAt = null,
    DateTime? ScheduledStartUtc = null)
{
    public string? ResolvedByName { get; init; }
}

/// <summary>What one run of the dispute step of the funds job did.</summary>
/// <param name="ReachedAdmins">Disputes whose supplier did not reply in time: they went to the admins.</param>
/// <param name="Overdue">Disputes whose decision target passed: the admins were told.</param>
/// <param name="RefundAlerts">Decisions whose refund did not go through: the admins were told.</param>
/// <param name="NoShowsOpened">Complaints CasaZen opened for a job nobody marked completed.</param>
/// <param name="Errors">Disputes the run could not handle (logged; the next run retries them).</param>
/// <param name="ClosedForCustomer">Disputes nobody decided within <c>SupplierPayments:DisputeCloseHours</c>: decided for the customer.</param>
public sealed record ServiceDisputesRun(
    int ReachedAdmins,
    int Overdue,
    int RefundAlerts,
    int NoShowsOpened,
    int Errors,
    int ClosedForCustomer = 0,
    int AiAssessed = 0,
    int AiApplied = 0)
{
    public static ServiceDisputesRun Empty { get; } = new(0, 0, 0, 0, 0);

    public bool HadWork => ReachedAdmins + Overdue + RefundAlerts + NoShowsOpened + Errors + ClosedForCustomer + AiAssessed + AiApplied > 0;
}

/// <summary>
/// The complaint and the dispute about a job paid through CasaZen (SP-15c-c, decisions VT-D1 and VT-D16): the payer reports a problem within the
/// window and the money CasaZen holds stops; the supplier replies; an admin decides — for the supplier (it is paid) or for the customer (the payer
/// gets back what the admin decides, at most the price minus the commission; CasaZen keeps its commission and the supplier is penalized).
/// </summary>
/// <remarks>
/// <para><b>Everything is under the payment lock</b> of the request (the same advisory lock the release and the refunds take, key: the request id) and
/// reads the payment again after it, so a complaint and a release never share the same euros: the one that takes the lock first wins and the other is
/// refused or finds the dispute. Every method that changes a dispute is idempotent: asking twice does what asking once does, and a decision that races
/// another is a 409 (<see cref="ServiceDisputeErrors.StateChanged"/>), never two decisions.</para>
/// <para><b>Stripe is called only for the refund of a decision for the customer</b>, outside the lock, with the idempotency key of the refund row that
/// was reserved with the decision. The payment stays <see cref="ServicePaymentStatus.Disputed"/> until that refund has succeeded; if it cannot, the
/// admins are told and the payment is not paid out.</para>
/// <para>The creation of a complaint is not behind the feature flag <c>SupplierOnlinePayments</c> (the money it stops is already held); the webhook
/// events and the job that follow it are not either.</para>
/// </remarks>
public interface IServiceDisputeService
{
    Task<ServiceDisputePayerView> OpenDisputeAsync(OpenServiceDisputeRequest request, CancellationToken cancellationToken = default);

    Task<ServiceDisputePayerView> WithdrawDisputeAsync(
        Guid serviceRequestId,
        ServiceDisputeOpener party,
        Guid? hostOrgId,
        CancellationToken cancellationToken = default);

    Task<ServiceDisputePayerView?> FindDisputeForPayerAsync(Guid serviceRequestId, CancellationToken cancellationToken = default);

    Task<ServicePaymentHostView?> FindPaymentForHostAsync(Guid serviceRequestId, Guid hostOrgId, CancellationToken cancellationToken = default);

    Task<string?> FindHostDocumentUrlAsync(Guid serviceRequestId, Guid hostOrgId, string reference, CancellationToken cancellationToken = default);

    Task<ServiceDisputeSupplierView?> FindDisputeForSupplierAsync(Guid serviceRequestId, Guid supplierOrgId, CancellationToken cancellationToken = default);

    Task<ServiceDisputeSupplierView> ReplyToDisputeAsync(
        Guid serviceRequestId,
        Guid supplierOrgId,
        string? text,
        CancellationToken cancellationToken = default);

    Task<ServiceDisputeSupplierView> ReplyToDisputeAsync(
        Guid serviceRequestId,
        Guid supplierOrgId,
        string? text,
        ServiceDisputeSupplierOffer offer,
        CancellationToken cancellationToken = default);

    Task<ServiceDisputePayerView> RequestHumanReviewAsPayerAsync(Guid serviceRequestId, Guid hostOrgId, CancellationToken cancellationToken = default);

    Task<ServiceDisputeSupplierView> RequestHumanReviewAsSupplierAsync(
        Guid serviceRequestId,
        Guid supplierOrgId,
        CancellationToken cancellationToken = default);

    Task<ServiceDisputePayerView> RequestHumanReviewAsCustomerAsync(Guid serviceRequestId, CancellationToken cancellationToken = default);

    /// <summary>The payer answers the supplier's offer to come back. Accepting keeps the dispute open: the payer withdraws it once the work is fine.</summary>
    Task<ServiceDisputePayerView> AnswerRedoAsync(
        Guid serviceRequestId,
        ServiceDisputeOpener party,
        Guid? hostOrgId,
        bool accept,
        CancellationToken cancellationToken = default);

    /// <summary>The work proof of a request (to-do list, photos, notes) for a payer whose access the caller already checked.</summary>
    Task<ServiceDisputeWorkProof?> FindWorkProofAsync(Guid serviceRequestId, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<Guid, ServiceDisputeBadge>> FindBadgesForHostAsync(
        IReadOnlyCollection<Guid> serviceRequestIds,
        Guid hostOrgId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<Guid, ServiceDisputeBadge>> FindBadgesForSupplierAsync(
        IReadOnlyCollection<Guid> serviceRequestIds,
        Guid supplierOrgId,
        CancellationToken cancellationToken = default);

    Task<AdminServiceDisputeCounts> CountDisputesAsync(CancellationToken cancellationToken = default);

    /// <summary>The disputes, paginated in SQL: with <c>OpenOnly</c> the work queue, the oldest first; otherwise the newest first.</summary>
    Task<(IReadOnlyList<AdminServiceDisputeSummary> Items, int TotalCount)> ListDisputesAsync(
        AdminServiceDisputeQuery query,
        CancellationToken cancellationToken = default);

    Task<AdminServiceDisputeDetail> GetDisputeAsync(Guid disputeId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Decides a dispute that reached the admins. For the supplier: the payment goes back to <see cref="ServicePaymentStatus.Held"/>, due now, and
    /// the supplier is paid by the funds job. For the customer: the refund of the amount decided is reserved in the same transaction (the supplier is not
    /// paid in between), asked of Stripe after it, and the payment leaves <see cref="ServicePaymentStatus.Disputed"/> only when it has succeeded; the
    /// supplier is penalized. The same decision twice answers the same; another decision on a decided dispute is a 409. Audited.
    /// </summary>
    Task<AdminServiceDisputeDetail> ResolveDisputeAsync(
        Guid disputeId,
        ResolveServiceDisputeRequest request,
        string actorUserId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The system job of the disputes (SP-15c-c), run by the funds job (<c>service-funds</c>, every five minutes): it sends to the admins the disputes whose
/// supplier did not reply in time, tells them when their target passed or the refund of a decision did not go through, and opens the complaint for a
/// job nobody marked completed once the time agreed for it ended (the no-show). Each dispute is handled on its own, under its lock; an error on one
/// is logged and counted, and the others go on.
/// </summary>
public interface IServiceDisputeJobService
{
    Task<ServiceDisputesRun> RunDisputesAsync(CancellationToken cancellationToken = default);
}

public enum SupplierDisputePenaltyKind
{
    DisputeLost,

    NoShow,
}

public sealed record SupplierDisputePenalty(Guid SupplierOrgId, Guid DisputeId, Guid ServiceRequestId, SupplierDisputePenaltyKind Kind, DateTime At);

/// <summary>
/// Where the penalty of a lost dispute goes (SP-15c-c, VT-D16/VT-D17). The weights of the ranking and the window of the events belong to the
/// reliability of the supplier (<c>SP-REL</c>, VT-D17): until they are approved nothing shows publicly. The default implementation only logs; a
/// failure of a sink never undoes a decision (it is logged), and the decision itself — the dispute row — is the source from which the events can be
/// rebuilt.
/// </summary>
public interface ISupplierDisputePenalties
{
    /// <summary>Records the penalty. Idempotent per <see cref="SupplierDisputePenalty.DisputeId"/>.</summary>
    Task RecordAsync(SupplierDisputePenalty penalty, CancellationToken cancellationToken = default);
}
