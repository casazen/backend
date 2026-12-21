namespace Casazen.Web.SupplierPayments.DTOs;

public sealed class ServicePaymentTermsDto
{
    public int AuthorizationValidityHours { get; set; }

    public int GuaranteeWindowHours { get; set; }

    public int DisputeSupplierReplyHours { get; set; }

    public int DisputeAiReviewHours { get; set; }

    public int DisputeDecisionTargetHours { get; set; }

    public int DisputeCloseHours { get; set; }
}
