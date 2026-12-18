using Casazen.Core.Entities.Enums;
using Casazen.Core.SupplierPayments.Enums;
using Casazen.Core.Suppliers;

namespace Casazen.Core.SupplierPayments;

public sealed record ServiceDisputeAiAssessment(
    ServiceDisputeStatus? Outcome,
    int? RefundCents,
    int Confidence,
    IReadOnlyList<string> Reasons,
    bool ProviderConfigured = true,
    IReadOnlyList<string>? ReasonsEn = null)
{
    public static ServiceDisputeAiAssessment NotAvailable { get; } = new(null, null, 0, [], ProviderConfigured: false);
}

public sealed record ServiceDisputeAiPolicy(bool AutoDecide, int ThresholdPercent, int? MaxAutoRefundCents)
{
    public static ServiceDisputeAiPolicy Default { get; } = new(false, ServiceDisputeAiRules.DefaultThresholdPercent, null);
}

public sealed record ServiceDisputeAiFacts(
    ServiceDisputeReason Reason,
    bool NoShow,
    bool SupplierReplied,
    int RefundableCents,
    DateTime OpenedAt);

public static class ServiceDisputeAiRules
{
    public const int MinThresholdPercent = 50;

    public const int MaxThresholdPercent = 100;

    public const int DefaultThresholdPercent = 90;

    public const int MaxReasons = 5;

    public const int MaxReasonLength = 300;

    public static TimeSpan MinReviewTime { get; } = TimeSpan.FromHours(1);

    public static string AskName(ServiceDisputeAsk ask) => ask switch
    {
        ServiceDisputeAsk.Redo => "redo",
        ServiceDisputeAsk.PartialRefund => "partial_refund",
        _ => "full_refund",
    };

    public static bool TryParseAsk(string? value, out ServiceDisputeAsk? ask)
    {
        ask = null;
        if (string.IsNullOrWhiteSpace(value))
            return true;

        foreach (var candidate in Enum.GetValues<ServiceDisputeAsk>())
        {
            if (string.Equals(AskName(candidate), value.Trim(), StringComparison.Ordinal))
            {
                ask = candidate;
                return true;
            }
        }

        return false;
    }

    public static string OfferName(ServiceDisputeSupplierOffer offer) => offer == ServiceDisputeSupplierOffer.Redo ? "redo" : "none";

    public static bool TryParseOffer(string? value, out ServiceDisputeSupplierOffer offer)
    {
        switch (value?.Trim())
        {
            case null or "" or "none":
                offer = ServiceDisputeSupplierOffer.None;
                return true;
            case "redo":
                offer = ServiceDisputeSupplierOffer.Redo;
                return true;
            default:
                offer = ServiceDisputeSupplierOffer.None;
                return false;
        }
    }

    public static string OutcomeName(ServiceDisputeStatus outcome) =>
        outcome == ServiceDisputeStatus.ResolvedForSupplier ? "for_supplier" : "for_customer";

    public static string HoldName(ServiceDisputeAiHold hold) => hold switch
    {
        ServiceDisputeAiHold.None => "none",
        ServiceDisputeAiHold.AutoOff => "auto_off",
        ServiceDisputeAiHold.BelowThreshold => "below_threshold",
        ServiceDisputeAiHold.RefundAboveMax => "refund_above_max",
        ServiceDisputeAiHold.ReasonOther => "reason_other",
        ServiceDisputeAiHold.NoSupplierReply => "no_supplier_reply",
        ServiceDisputeAiHold.NoShow => "no_show",
        ServiceDisputeAiHold.NoTimeToReview => "no_time_to_review",
        ServiceDisputeAiHold.Unavailable => "unavailable",
        ServiceDisputeAiHold.Changed => "changed",
        _ => "invalid",
    };

    public static bool ValidPolicy(int thresholdPercent, int? maxAutoRefundCents) =>
        thresholdPercent is >= MinThresholdPercent and <= MaxThresholdPercent
        && maxAutoRefundCents is null or (> 0 and <= ServiceRequestLimits.MaxAmountCents);

    public static bool IsValid(ServiceDisputeAiAssessment assessment, int refundableCents) =>
        assessment.Confidence is >= 0 and <= 100
        && assessment.Outcome switch
        {
            ServiceDisputeStatus.ResolvedForSupplier => assessment.RefundCents is null or 0,
            ServiceDisputeStatus.ResolvedForCustomer => assessment.RefundCents is { } refund && refund > 0 && refund <= refundableCents,
            _ => false,
        };

    // The AI decides alone only on a dispute both sides spoke in, with a reason it can weigh, above the threshold and within the refund the staff
    // allows. A refund needs a maximum set by the staff: without one, the AI only proposes. Everything else goes to a person (GDPR art. 22: each
    // automatic decision can be sent to a person by either party before it applies).
    public static ServiceDisputeAiHold Hold(
        ServiceDisputeAiPolicy policy,
        ServiceDisputeAiAssessment assessment,
        ServiceDisputeAiFacts facts,
        TimeSpan closeTime,
        DateTime now)
    {
        if (!assessment.ProviderConfigured)
            return ServiceDisputeAiHold.Unavailable;
        if (!IsValid(assessment, facts.RefundableCents))
            return ServiceDisputeAiHold.Invalid;
        if (facts.NoShow)
            return ServiceDisputeAiHold.NoShow;
        if (!facts.SupplierReplied)
            return ServiceDisputeAiHold.NoSupplierReply;
        if (facts.Reason == ServiceDisputeReason.Other)
            return ServiceDisputeAiHold.ReasonOther;
        if (assessment.Confidence < policy.ThresholdPercent)
            return ServiceDisputeAiHold.BelowThreshold;
        if (assessment.Outcome == ServiceDisputeStatus.ResolvedForCustomer
            && (policy.MaxAutoRefundCents is not { } max || assessment.RefundCents > max))
        {
            return ServiceDisputeAiHold.RefundAboveMax;
        }

        if (!policy.AutoDecide)
            return ServiceDisputeAiHold.AutoOff;

        return ServiceDisputeRules.CloseBy(facts.OpenedAt, closeTime) - now < MinReviewTime
            ? ServiceDisputeAiHold.NoTimeToReview
            : ServiceDisputeAiHold.None;
    }

    public static DateTime AppliesAt(DateTime now, DateTime openedAt, TimeSpan reviewTime, TimeSpan closeTime)
    {
        var review = now + reviewTime;
        var closeBy = ServiceDisputeRules.CloseBy(openedAt, closeTime);
        return review < closeBy ? review : closeBy;
    }

    public static bool CanRequestHumanReview(ServiceDisputeStatus status, DateTime? appliesAt, DateTime? requestedAt) =>
        ServiceDisputeRules.IsOpen(status) && appliesAt is not null && requestedAt is null;

    public static IReadOnlyList<string> CleanReasons(IEnumerable<string?> reasons) =>
        reasons
            .Select(r => r?.Replace('\n', ' ').Replace('\r', ' ').Trim())
            .Where(r => !string.IsNullOrEmpty(r) && !r.Any(char.IsControl))
            .Select(r => r!.Length > MaxReasonLength ? r[..MaxReasonLength] : r!)
            .Take(MaxReasons)
            .ToList();
}
