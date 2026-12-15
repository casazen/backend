using System.ComponentModel.DataAnnotations;

namespace Casazen.Core.Entities;

public sealed class GuestSupplierOffer
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid HostOrgId { get; set; }
    public Guid PropertyId { get; set; }
    public Guid ServiceId { get; set; }
    public Guid SupplierOrgId { get; set; }
    public bool HostOrigin { get; set; }
    public int CommissionBasisPoints { get; set; }
    public bool Accepted { get; set; }
    public bool Enabled { get; set; }
    [Timestamp] public uint Version { get; set; }
}

public sealed class GuestSupplierOrder
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid HostOrgId { get; set; }
    public Guid BookingId { get; set; }
    public Guid PropertyId { get; set; }
    public Guid OfferId { get; set; }
    public Guid SupplierOrgId { get; set; }
    public Guid RequestId { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? CustomerBillingJson { get; set; }
    [System.Text.Json.Serialization.JsonIgnore, System.ComponentModel.DataAnnotations.Schema.Column(TypeName = "jsonb")]
    public string? BillingJson { get; set; }
    public DateTime? BillingNextAttemptAt { get; set; }
    public bool HostOrigin { get; set; }
    [MaxLength(250)] public required string ServiceName { get; set; }
    [MaxLength(250)] public required string SupplierName { get; set; }
    public int CommissionBasisPoints { get; set; }
    // The currency of the supplier and of the property; the card is charged, refunded and paid out in it. Fixed when the order is created.
    [Required, MaxLength(3)] public string Currency { get; set; } = "EUR";
    public int SupplierPriceCents { get; set; }
    public int CommissionCents { get; set; }

    /// <summary>The order includes CasaZen marketplace protection. Refunds include the corresponding share of the commission.</summary>
    public bool Guaranteed { get; set; }
    public int RefundCents { get; set; }
    public string? CaseFileJson { get; set; }
    public bool HumanReviewPending { get; set; }
    [MaxLength(32)] public string? RefundStatus { get; set; }
    public int RefundRequestedCents { get; set; }
    public Guid? StripeRefundAttempt { get; set; }
    public DateTime? StripeRefundAttemptedAt { get; set; }
    [MaxLength(255)] public string? StripeRefundId { get; set; }
    [MaxLength(32)] public string? BankDisputeStatus { get; set; }
    public int BankLossCents { get; set; }
    public string? BankDisputesJson { get; set; }
    public DateTime? StripeCheckoutStartedAt { get; set; }
    public bool StripeSandbox { get; set; }
    public bool StripeLive { get; set; }
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool StripeManaged => StripeSandbox || StripeLive;
    [MaxLength(2000)] public string? CompletionReport { get; set; }
    public bool StripeDeferred { get; set; }
    public DateTime? ExpectedSupplierConfirmationAt { get; set; }
    public DateTime? StripeCaptureBefore { get; set; }
    public DateTime? StripeSetupConsentAt { get; set; }
    [MaxLength(64)] public string? StripeSetupConsentVersion { get; set; }
    [MaxLength(255)] public string? StripeSetupIntentId { get; set; }
    [MaxLength(255)] public string? StripeCustomerId { get; set; }
    [MaxLength(255)] public string? StripeExpiredHoldIntentId { get; set; }
    [MaxLength(255)] public string? StripePaymentIntentId { get; set; }
    [MaxLength(255)] public string? StripePayoutChargeId { get; set; }
    public int? StripeCardFeeCents { get; set; }
    public int StripeSupplierTransferCents { get; set; }
    public int StripeHostTransferCents { get; set; }
    [MaxLength(255)] public string? StripeSupplierTransferId { get; set; }
    [MaxLength(255)] public string? StripeHostTransferId { get; set; }
    [MaxLength(255)] public string? StripeSupplierDestination { get; set; }
    [MaxLength(255)] public string? StripeHostDestination { get; set; }
    public DateTime? StripePayoutClaimedAt { get; set; }
    public DateTime? StripeReleasedAt { get; set; }
    public DateTime? StripePayoutAttemptAfter { get; set; }
    [MaxLength(255)] public string? StripePayoutFailureCode { get; set; }
    public GuestSupplierOrderState State { get; set; }
    public DateTime RequestedFor { get; set; }
    public DateTime? ScheduledEndUtc { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    [MaxLength(2000)] public string? RequestNote { get; set; }
    [MaxLength(2000)] public string? Complaint { get; set; }
    [MaxLength(2000)] public string? SupplierReply { get; set; }
    [MaxLength(2000)] public string? Decision { get; set; }
    [Timestamp] public uint Version { get; set; }
}

public enum GuestSupplierOrderState
{
    PendingQuote,
    Quoted,
    Authorized,
    CardSaved,
    Accepted,
    Declined,
    Completed,
    Disputed,
    Resolved,
    Released,
    PaymentActionRequired,
    PaymentFailed,
    PaymentProcessing
}
