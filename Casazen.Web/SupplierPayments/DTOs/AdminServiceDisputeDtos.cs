using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Contracts;
using Casazen.Core.Suppliers;
using Casazen.Web.DTOs.ServiceRequests;

namespace Casazen.Web.DTOs.Admin;

public class AdminServiceDisputeDto
{
    public Guid Id { get; set; }

    public Guid ServiceRequestId { get; set; }

    public Guid PaymentId { get; set; }

    public Guid SupplierOrgId { get; set; }

    public string SupplierName { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public string Reason { get; set; } = string.Empty;

    public string OpenedBy { get; set; } = string.Empty;

    public bool NoShow { get; set; }

    public DateTime OpenedAt { get; set; }

    public DateTime SupplierReplyDueAt { get; set; }

    public DateTime? SupplierRepliedAt { get; set; }

    public DateTime? DecisionDueAt { get; set; }

    public bool Overdue { get; set; }

    public DateTime? ResolvedAt { get; set; }

    public int AmountCents { get; set; }

    public int NetCents { get; set; }

    public int RefundedCents { get; set; }

    public int RefundableCents { get; set; }

    public int? DecidedRefundCents { get; set; }

    public bool Settled { get; set; }

    public bool Guaranteed { get; set; }

    public string? Ask { get; set; }

    public ServiceDisputeAiDto? Ai { get; set; }

    public Guid? PropertyId { get; set; }

    public string? PropertyName { get; set; }

    public string? Location { get; set; }

    /// <summary><c>host</c> or <c>private</c> (the customer of a showcase).</summary>
    public string PayerKind { get; set; } = "host";

    public string? PayerName { get; set; }

    public string Currency { get; set; } = "EUR";

    public DateTime? AutoRefundAt { get; set; }

    public string? RequestNumber { get; set; }

    public string? ServiceName { get; set; }

    public string? Category { get; set; }

    public static AdminServiceDisputeDto From(AdminServiceDisputeSummary summary) => Fill(new AdminServiceDisputeDto(), summary);

    protected static T Fill<T>(T dto, AdminServiceDisputeSummary summary)
        where T : AdminServiceDisputeDto
    {
        dto.Id = summary.Id;
        dto.ServiceRequestId = summary.ServiceRequestId;
        dto.PaymentId = summary.ServiceRequestPaymentId;
        dto.SupplierOrgId = summary.SupplierOrgId;
        dto.SupplierName = summary.SupplierName;
        dto.Status = summary.Status.ToString();
        dto.Reason = ServiceDisputeRules.ReasonName(summary.Reason);
        dto.OpenedBy = ServiceDisputeRules.OpenerName(summary.OpenedBy);
        dto.NoShow = summary.NoShow;
        dto.OpenedAt = AsUtc(summary.OpenedAt);
        dto.SupplierReplyDueAt = AsUtc(summary.SupplierReplyDueAt);
        dto.SupplierRepliedAt = summary.SupplierRepliedAt is { } repliedAt ? AsUtc(repliedAt) : null;
        dto.DecisionDueAt = summary.DecisionDueAt is { } dueAt ? AsUtc(dueAt) : null;
        dto.Overdue = summary.Overdue;
        dto.ResolvedAt = summary.ResolvedAt is { } resolvedAt ? AsUtc(resolvedAt) : null;
        dto.AmountCents = summary.AmountCents;
        dto.NetCents = summary.NetCents;
        dto.RefundedCents = summary.RefundedCents;
        dto.RefundableCents = summary.RefundableCents;
        dto.DecidedRefundCents = summary.DecidedRefundCents;
        dto.Settled = summary.Settled;
        dto.Guaranteed = summary.Guaranteed;
        dto.Ask = summary.Ask is { } ask ? ServiceDisputeAiRules.AskName(ask) : null;
        dto.Ai = ServiceDisputeAiDto.From(summary.Ai);
        dto.PropertyId = summary.PropertyId;
        dto.PropertyName = summary.PropertyName;
        dto.Location = summary.Location;
        dto.PayerKind = summary.PayerKind == ServicePayerKind.Private ? "private" : "host";
        dto.PayerName = summary.PayerName;
        dto.Currency = summary.Currency;
        dto.AutoRefundAt = summary.AutoRefundAt is { } refundAt ? AsUtc(refundAt) : null;
        dto.ServiceName = summary.ServiceName;
        dto.RequestNumber = summary.RequestNumber;
        dto.Category = summary.Category;
        return dto;
    }

    protected static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

public sealed class AdminServiceDisputeDetailDto : AdminServiceDisputeDto
{
    public string PaymentStatus { get; set; } = string.Empty;

    public int CommissionCents { get; set; }

    public string RequestStatus { get; set; } = string.Empty;

    public DateTime? ScheduledStartUtc { get; set; }
    public DateTime? ScheduledEndUtc { get; set; }

    public string? CustomerText { get; set; }

    public string? SupplierReply { get; set; }

    public string? AdminNote { get; set; }

    public string? ResolvedByUserId { get; set; }

    public string? ResolvedByName { get; set; }

    public string SupplierOffer { get; set; } = "none";

    public IReadOnlyList<ServiceDisputePhotoDto> Photos { get; set; } = [];

    public AdminServiceDisputeWorkProofDto? WorkProof { get; set; }

    public string RedoAnswer { get; set; } = "none";

    public DateTime? RedoAnsweredAt { get; set; }

    public static AdminServiceDisputeDetailDto From(AdminServiceDisputeDetail detail)
    {
        var dto = Fill(new AdminServiceDisputeDetailDto(), detail.Summary);
        dto.PaymentStatus = detail.PaymentStatus.ToString();
        dto.CommissionCents = detail.CommissionCents;
        dto.ServiceName = detail.ServiceName;
        dto.RequestStatus = detail.RequestStatus.ToString();
        dto.ScheduledStartUtc = detail.ScheduledStartUtc is { } start ? AsUtc(start) : null;
        dto.ScheduledEndUtc = detail.ScheduledEndUtc is { } end ? AsUtc(end) : null;
        dto.CustomerText = detail.CustomerText;
        dto.SupplierReply = detail.SupplierReply;
        dto.AdminNote = detail.AdminNote;
        dto.ResolvedByUserId = detail.ResolvedByUserId;
        dto.ResolvedByName = detail.ResolvedByName;
        dto.Category = detail.Category;
        dto.SupplierOffer = ServiceDisputeAiRules.OfferName(detail.SupplierOffer);
        dto.Photos = ServiceDisputePhotoDto.From(detail.Photos, $"/api/admin/service-payment-disputes/{dto.Id}/photos");
        dto.WorkProof = AdminServiceDisputeWorkProofDto.From(dto.Id, detail.WorkProof);
        dto.RedoAnswer = ServiceDisputePayerDto.RedoAnswerName(detail.RedoAnswer);
        dto.RedoAnsweredAt = detail.RedoAnsweredAt is { } answeredAt ? AsUtc(answeredAt) : null;
        return dto;
    }
}

public sealed class AdminServiceDisputeWorkProofDto
{
    public string? ProofKind { get; set; }

    public IReadOnlyList<ServiceRequestChecklistItemDto> Checklist { get; set; } = [];

    public IReadOnlyList<ServiceRequestWorkPhotoDto> Photos { get; set; } = [];

    public string? CompletionNotes { get; set; }

    public DateTime? StartedAt { get; set; }

    public DateTime? CompletedAt { get; set; }

    public static AdminServiceDisputeWorkProofDto? From(Guid disputeId, ServiceDisputeWorkProof? proof) =>
        From(proof, photoId => $"/api/admin/service-payment-disputes/{disputeId}/work-photos/{photoId}");

    public static AdminServiceDisputeWorkProofDto? From(ServiceDisputeWorkProof? proof, Func<Guid, string> photoUrl) => proof is null
        ? null
        : new AdminServiceDisputeWorkProofDto
        {
            ProofKind = proof.ProofKind,
            Checklist = proof.Checklist.Select(item => new ServiceRequestChecklistItemDto
            {
                Id = item.Id,
                Label = item.Label,
                Done = item.DoneAt is not null,
                DoneAt = item.DoneAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
            }).ToList(),
            Photos = proof.Photos.Select(photo => new ServiceRequestWorkPhotoDto
            {
                Id = photo.Id,
                Url = photoUrl(photo.Id),
                UploadedAt = DateTime.SpecifyKind(photo.UploadedAt, DateTimeKind.Utc),
                Phase = photo.Phase.ToString(),
            }).ToList(),
            CompletionNotes = proof.CompletionNotes,
            StartedAt = proof.StartedAt is { } started ? DateTime.SpecifyKind(started, DateTimeKind.Utc) : null,
            CompletedAt = proof.CompletedAt is { } completed ? DateTime.SpecifyKind(completed, DateTimeKind.Utc) : null,
        };
}

public sealed class AdminServiceDisputeCountsDto
{
    public int ToDecide { get; set; }

    public int Ai { get; set; }

    public int All { get; set; }

    public int AwaitingSupplier { get; set; }
}

public sealed class ServiceDisputeAiSettingsDto
{
    public bool AutoDecide { get; set; }

    public int ConfidenceThresholdPercent { get; set; }

    public int? MaxAutoRefundCents { get; set; }

    public bool ProviderConfigured { get; set; }

    public int MinThresholdPercent { get; set; } = ServiceDisputeAiRules.MinThresholdPercent;

    public int MaxThresholdPercent { get; set; } = ServiceDisputeAiRules.MaxThresholdPercent;

    public int ReviewHours { get; set; }

    public DateTime? UpdatedAt { get; set; }

    public static ServiceDisputeAiSettingsDto From(ServiceDisputeAiSettingsView view, int reviewHours) => new()
    {
        AutoDecide = view.Policy.AutoDecide,
        ConfidenceThresholdPercent = view.Policy.ThresholdPercent,
        MaxAutoRefundCents = view.Policy.MaxAutoRefundCents,
        ProviderConfigured = view.ProviderConfigured,
        ReviewHours = reviewHours,
        UpdatedAt = view.UpdatedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
    };
}

public sealed class UpdateServiceDisputeAiSettingsBody
{
    public bool AutoDecide { get; set; }

    [Range(ServiceDisputeAiRules.MinThresholdPercent, ServiceDisputeAiRules.MaxThresholdPercent, ErrorMessage = ServiceDisputeErrors.AiSettingsInvalidMessageKey)]
    public int ConfidenceThresholdPercent { get; set; } = ServiceDisputeAiRules.DefaultThresholdPercent;

    [Range(1, ServiceRequestLimits.MaxAmountCents, ErrorMessage = ServiceDisputeErrors.AiSettingsInvalidMessageKey)]
    public int? MaxAutoRefundCents { get; set; }

    public ServiceDisputeAiPolicy ToPolicy() => new(AutoDecide, ConfidenceThresholdPercent, MaxAutoRefundCents);
}

public sealed class ResolveServiceDisputeBody
{
    [Required(ErrorMessage = ServiceDisputeErrors.OutcomeInvalidMessageKey)]
    [MaxLength(32, ErrorMessage = ServiceDisputeErrors.OutcomeInvalidMessageKey)]
    public string? Outcome { get; set; }

    [Range(1, ServiceRequestLimits.MaxAmountCents, ErrorMessage = ServiceDisputeErrors.RefundInvalidMessageKey)]
    public int? RefundCents { get; set; }

    /// <summary>The admin's internal note, at most 1000 characters. It is kept encrypted, never shown to the parties and never sent to Stripe.</summary>
    [MaxLength(ServiceDisputeLimits.TextMaxLength + 200, ErrorMessage = ServiceDisputeErrors.FormInvalidMessageKey)]
    public string? Note { get; set; }

    public ResolveServiceDisputeRequest ToRequest() => new(Outcome, RefundCents, Note);
}
