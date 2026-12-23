using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Enums;
using Casazen.Core.Suppliers;

namespace Casazen.Web.DTOs.ServiceRequests;

public sealed class ReportServiceProblemRequest
{
    [Required(ErrorMessage = ServiceDisputeErrors.FormInvalidMessageKey)]
    [MaxLength(32, ErrorMessage = ServiceDisputeErrors.FormInvalidMessageKey)]
    public string? Reason { get; set; }

    [MaxLength(ServiceDisputeLimits.TextMaxLength + 200, ErrorMessage = ServiceDisputeErrors.FormInvalidMessageKey)]
    public string? Text { get; set; }

    /// <summary><c>redo</c>, <c>partial_refund</c> or <c>full_refund</c>; read only with <c>Features:ServiceDisputeEvidence</c> on.</summary>
    [MaxLength(32, ErrorMessage = ServiceDisputeErrors.FormInvalidMessageKey)]
    public string? Ask { get; set; }
}

public sealed class ReplyToServiceDisputeRequest
{
    /// <summary>Required unless <see cref="Offer"/> is <c>redo</c> (the one-tap answer).</summary>
    [MaxLength(ServiceDisputeLimits.TextMaxLength + 200, ErrorMessage = ServiceDisputeErrors.FormInvalidMessageKey)]
    public string? Text { get; set; }

    /// <summary><c>none</c> (default) or <c>redo</c>: "I come back to fix it today".</summary>
    [MaxLength(16, ErrorMessage = ServiceDisputeErrors.FormInvalidMessageKey)]
    public string? Offer { get; set; }
}

public sealed class ServiceDisputePhotoDto
{
    public Guid Id { get; set; }

    /// <summary><c>payer</c> or <c>supplier</c>.</summary>
    public string Side { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    public DateTime AddedAt { get; set; }

    public static IReadOnlyList<ServiceDisputePhotoDto> From(IReadOnlyList<ServiceDisputePhoto>? photos, string? basePath) =>
        (photos ?? []).Select(photo => new ServiceDisputePhotoDto
        {
            Id = photo.Id,
            Side = ServiceDisputeEvidence.SideName(photo.Side),
            Url = basePath is null ? string.Empty : $"{basePath}/{photo.Id}",
            AddedAt = DateTime.SpecifyKind(photo.AddedAt, DateTimeKind.Utc),
        }).ToList();
}

public sealed class ServiceDisputeAiDto
{
    /// <summary>The things the AI is never given: the photos themselves and the payment data.</summary>
    public static readonly IReadOnlyList<string> NeverRead = ["photos", "payment_data"];

    /// <summary><c>for_customer</c>, <c>for_supplier</c> or null when the AI could not read the dispute.</summary>
    public string? Outcome { get; set; }

    public int? RefundCents { get; set; }

    public int? Confidence { get; set; }

    public IReadOnlyList<string> Reasons { get; set; } = [];

    public IReadOnlyList<string> ReasonsEn { get; set; } = [];

    public IReadOnlyList<string> Read { get; set; } = [];

    public IReadOnlyList<string> NotRead { get; set; } = NeverRead;

    /// <summary>Why it does not decide alone: <c>none</c> (it decides), <c>auto_off</c>, <c>below_threshold</c>, <c>refund_above_max</c>, ….</summary>
    public string? Hold { get; set; }

    public DateTime? AssessedAt { get; set; }

    public DateTime? AppliesAt { get; set; }

    public bool DecidedByAi { get; set; }

    public DateTime? HumanReviewRequestedAt { get; set; }

    /// <summary><c>payer</c> or <c>supplier</c>.</summary>
    public string? HumanReviewRequestedBy { get; set; }

    public DateTime? ReviewDueAt { get; set; }

    public static ServiceDisputeAiDto? From(ServiceDisputeAiView? view) => view is null
        ? null
        : new ServiceDisputeAiDto
        {
            Outcome = view.Outcome is { } outcome ? ServiceDisputeAiRules.OutcomeName(outcome) : null,
            RefundCents = view.RefundCents,
            Confidence = view.Confidence,
            Reasons = view.Reasons,
            ReasonsEn = view.ReasonsEn ?? [],
            Read = view.Read,
            Hold = view.Hold is { } hold ? ServiceDisputeAiRules.HoldName(hold) : null,
            AssessedAt = Utc(view.AssessedAt),
            AppliesAt = Utc(view.AppliesAt),
            DecidedByAi = view.DecidedByAi,
            HumanReviewRequestedAt = Utc(view.HumanReviewRequestedAt),
            HumanReviewRequestedBy = view.HumanReviewRequestedBy is { } party ? ServiceDisputeEvidence.SideName(party) : null,
            ReviewDueAt = Utc(view.ReviewDueAt),
        };

    private static DateTime? Utc(DateTime? value) => value is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null;
}

public sealed class ServiceDisputePayerDto
{
    public Guid Id { get; set; }

    public string Status { get; set; } = string.Empty;

    public string Reason { get; set; } = string.Empty;

    public string OpenedBy { get; set; } = string.Empty;

    public bool NoShow { get; set; }

    public string? Text { get; set; }

    public DateTime OpenedAt { get; set; }

    public DateTime SupplierReplyDueAt { get; set; }

    public bool SupplierReplied { get; set; }

    public DateTime? ResolvedAt { get; set; }

    public int? RefundCents { get; set; }

    public bool Settled { get; set; }

    public string? Ask { get; set; }

    public string SupplierOffer { get; set; } = "none";

    public string? SupplierReply { get; set; }

    public IReadOnlyList<ServiceDisputePhotoDto> Photos { get; set; } = [];

    public bool CanAddPhotos { get; set; }

    public ServiceDisputeAiDto? Ai { get; set; }

    public bool CanRequestHumanReview { get; set; }

    /// <summary><c>none</c>, <c>accepted</c> or <c>declined</c>: the payer's answer to the supplier's offer to come back.</summary>
    public string RedoAnswer { get; set; } = "none";

    public DateTime? RedoAnsweredAt { get; set; }

    public bool CanAnswerRedo { get; set; }

    public DateTime? SupplierRepliedAt { get; set; }

    public DateTime? DecideBy { get; set; }

    public string Currency { get; set; } = "EUR";

    public static ServiceDisputePayerDto From(ServiceDisputePayerView view, string? photoBasePath = null) => new()
    {
        Id = view.Id,
        Status = view.Status.ToString(),
        Reason = ServiceDisputeRules.ReasonName(view.Reason),
        OpenedBy = ServiceDisputeRules.OpenerName(view.OpenedBy),
        NoShow = view.NoShow,
        Text = view.Text,
        OpenedAt = AsUtc(view.OpenedAt),
        SupplierReplyDueAt = AsUtc(view.SupplierReplyDueAt),
        SupplierReplied = view.SupplierReplied,
        ResolvedAt = view.ResolvedAt is { } at ? AsUtc(at) : null,
        RefundCents = view.RefundCents,
        Settled = view.Settled,
        Ask = view.Ask is { } ask ? ServiceDisputeAiRules.AskName(ask) : null,
        SupplierOffer = ServiceDisputeAiRules.OfferName(view.SupplierOffer),
        SupplierReply = view.SupplierReply,
        Photos = ServiceDisputePhotoDto.From(view.Photos, photoBasePath),
        CanAddPhotos = view.CanAddPhotos && photoBasePath is not null,
        Ai = ServiceDisputeAiDto.From(view.Ai),
        CanRequestHumanReview = view.CanRequestHumanReview,
        RedoAnswer = RedoAnswerName(view.RedoAnswer),
        RedoAnsweredAt = view.RedoAnsweredAt is { } answeredAt ? AsUtc(answeredAt) : null,
        CanAnswerRedo = view.CanAnswerRedo,
        SupplierRepliedAt = view.SupplierRepliedAt is { } supplierRepliedAt ? AsUtc(supplierRepliedAt) : null,
        DecideBy = view.DecideBy is { } decideBy ? AsUtc(decideBy) : null,
        Currency = view.Currency,
    };

    public static string RedoAnswerName(ServiceDisputeRedoAnswer answer) => answer switch
    {
        ServiceDisputeRedoAnswer.Accepted => "accepted",
        ServiceDisputeRedoAnswer.Declined => "declined",
        _ => "none",
    };

    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

public sealed class AnswerRedoRequest
{
    public bool Accept { get; set; }
}

public sealed class ServiceDisputeSupplierDto
{
    public Guid Id { get; set; }

    public Guid ServiceRequestId { get; set; }

    public string Status { get; set; } = string.Empty;

    public string Reason { get; set; } = string.Empty;

    public string OpenedBy { get; set; } = string.Empty;

    public bool NoShow { get; set; }

    public string? CustomerText { get; set; }

    public DateTime OpenedAt { get; set; }

    public DateTime ReplyDueAt { get; set; }

    public string? Reply { get; set; }

    public DateTime? RepliedAt { get; set; }

    public bool CanReply { get; set; }

    public DateTime? ResolvedAt { get; set; }

    public int? RefundCents { get; set; }

    public string? Ask { get; set; }

    public string SupplierOffer { get; set; } = "none";

    public IReadOnlyList<ServiceDisputePhotoDto> Photos { get; set; } = [];

    public bool CanAddPhotos { get; set; }

    public ServiceDisputeAiDto? Ai { get; set; }

    public bool CanRequestHumanReview { get; set; }

    public string RedoAnswer { get; set; } = "none";

    public DateTime? RedoAnsweredAt { get; set; }

    public string Currency { get; set; } = "EUR";

    public static ServiceDisputeSupplierDto From(ServiceDisputeSupplierView view) => new()
    {
        Id = view.Id,
        ServiceRequestId = view.ServiceRequestId,
        Status = view.Status.ToString(),
        Reason = ServiceDisputeRules.ReasonName(view.Reason),
        OpenedBy = ServiceDisputeRules.OpenerName(view.OpenedBy),
        NoShow = view.NoShow,
        CustomerText = view.CustomerText,
        OpenedAt = AsUtc(view.OpenedAt),
        ReplyDueAt = AsUtc(view.ReplyDueAt),
        Reply = view.Reply,
        RepliedAt = view.RepliedAt is { } repliedAt ? AsUtc(repliedAt) : null,
        CanReply = view.CanReply,
        ResolvedAt = view.ResolvedAt is { } resolvedAt ? AsUtc(resolvedAt) : null,
        RefundCents = view.RefundCents,
        Ask = view.Ask is { } ask ? ServiceDisputeAiRules.AskName(ask) : null,
        SupplierOffer = ServiceDisputeAiRules.OfferName(view.SupplierOffer),
        Photos = ServiceDisputePhotoDto.From(view.Photos, $"/api/supplier/requests/{view.ServiceRequestId}/dispute/photos"),
        CanAddPhotos = view.CanAddPhotos,
        Ai = ServiceDisputeAiDto.From(view.Ai),
        CanRequestHumanReview = view.CanRequestHumanReview,
        RedoAnswer = ServiceDisputePayerDto.RedoAnswerName(view.RedoAnswer),
        RedoAnsweredAt = view.RedoAnsweredAt is { } answeredAt ? AsUtc(answeredAt) : null,
        Currency = view.Currency,
    };

    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

public sealed class ServicePaymentHostDto
{
    public string Status { get; set; } = string.Empty;

    public bool HeldByCasaZen { get; set; }

    public bool Guaranteed { get; set; }

    public int AmountCents { get; set; }

    public int GuaranteeCents { get; set; }

    public int RefundedCents { get; set; }

    public DateTime? ReleaseAt { get; set; }

    public bool CanConfirmOk { get; set; }

    public bool CanReportProblem { get; set; }

    public string Currency { get; set; } = "EUR";

    public HostStripeHistory? StripeHistory { get; set; }

    public static ServicePaymentHostDto From(ServicePaymentHostView view) => new()
    {
        Status = view.Status.ToString(),
        HeldByCasaZen = view.HeldByCasaZen,
        Guaranteed = view.Guaranteed,
        AmountCents = view.AmountCents,
        GuaranteeCents = view.GuaranteeCents,
        RefundedCents = view.RefundedCents,
        ReleaseAt = view.ReleaseAt is { } releaseAt ? DateTime.SpecifyKind(releaseAt, DateTimeKind.Utc) : null,
        StripeHistory = view.StripeHistory,
        CanConfirmOk = view.CanConfirmOk,
        CanReportProblem = view.CanReportProblem,
        Currency = view.Currency,
    };
}

public sealed class ServiceDisputeBadgeDto
{
    public string Status { get; set; } = string.Empty;

    public DateTime ReplyDueAt { get; set; }

    public string RedoAnswer { get; set; } = "none";

    public DateTime? AiAppliesAt { get; set; }

    public string? Reason { get; set; }

    public static ServiceDisputeBadgeDto From(ServiceDisputeBadge badge) => new()
    {
        Status = badge.Status.ToString(),
        ReplyDueAt = DateTime.SpecifyKind(badge.SupplierReplyDueAt, DateTimeKind.Utc),
        RedoAnswer = ServiceDisputePayerDto.RedoAnswerName(badge.RedoAnswer),
        AiAppliesAt = badge.AiAppliesAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
        Reason = badge.Reason is { } reason ? ServiceDisputeRules.ReasonName(reason) : null,
    };

    public static Task AttachAsync(
        IReadOnlyList<ServiceRequestDto> items,
        Func<IReadOnlyCollection<Guid>, Task<IReadOnlyDictionary<Guid, ServiceDisputeBadge>>> find) =>
        AttachAsync(items, item => item.Id, item => item.PaymentMode, (item, badge) => item.Dispute = badge, find);

    public static Task AttachAsync(
        IReadOnlyList<Casazen.Web.DTOs.Supplier.SupplierServiceRequestDto> items,
        Func<IReadOnlyCollection<Guid>, Task<IReadOnlyDictionary<Guid, ServiceDisputeBadge>>> find) =>
        AttachAsync(items, item => item.Id, item => item.PaymentMode, (item, badge) => item.Dispute = badge, find);

    // Only a job paid through CasaZen can have a dispute: the others are not looked up.
    private static async Task AttachAsync<T>(
        IReadOnlyList<T> items,
        Func<T, Guid> idOf,
        Func<T, string> paymentModeOf,
        Action<T, ServiceDisputeBadgeDto> set,
        Func<IReadOnlyCollection<Guid>, Task<IReadOnlyDictionary<Guid, ServiceDisputeBadge>>> find)
    {
        var ids = items.Where(item => paymentModeOf(item) == nameof(ServiceRequestPaymentMode.Online)).Select(idOf).ToArray();
        if (ids.Length == 0)
            return;

        var badges = await find(ids);
        foreach (var item in items)
        {
            if (badges.TryGetValue(idOf(item), out var badge))
                set(item, From(badge));
        }
    }
}
