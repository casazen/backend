using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

/// <summary>
/// A paid CasaZen SaaS invoice (Stripe <c>invoice.paid</c>). Since PL-13 (A1-08) every tax figure is copied from the
/// Stripe invoice computed by Stripe Tax: CasaZen stores what was actually charged and never applies a rate of its own.
/// </summary>
[Table("PlatformInvoices")]
public class PlatformInvoice : ITenantOwned
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(24)] public string? AutomationKind { get; set; }
    [MaxLength(24)] public string? Origin { get; set; }
    [MaxLength(160)] public string? CommissionKey { get; set; }
    public string? SourceSnapshot { get; set; }
    public string? RecipientSnapshot { get; set; }
    public decimal? CommissionAmount { get; set; }
    public int? FiscalSequence { get; set; }
    [MaxLength(20)] public string? FiscalNumber { get; set; }
    public DateOnly? FiscalDate { get; set; }
    [MaxLength(255)] public string? AssignedTo { get; set; }
    public DateTime? AssignedAt { get; set; }

    public string? DraftJson { get; set; }
    [ConcurrencyCheck] public Guid DraftVersion { get; set; }
    [MaxLength(255)] public string? DraftUpdatedBy { get; set; }
    public DateTime? DraftUpdatedAt { get; set; }
    public Guid? CreditForId { get; set; }
    [MaxLength(32)] public string? DispatchState { get; set; }
    public DateTime? ApprovedAt { get; set; }
    [MaxLength(255)] public string? ApprovedBy { get; set; }
    public bool? ApprovedSandbox { get; set; }
    public byte[]? Receipt { get; set; }
    [MaxLength(64)] public string? ReceiptMimeType { get; set; }
    [MaxLength(255)] public string? PreservationRecordedBy { get; set; }
    public string? EventHistory { get; set; }

    public Guid OrgId { get; set; }

    [MaxLength(255)]
    public string? StripeInvoiceId { get; set; }

    [MaxLength(100)]
    public string? StripeInvoiceNumber { get; set; }

    [MaxLength(3)]
    public string? Currency { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal AmountExVat { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal VatAmount { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal TotalAmount { get; set; }

    [Required, MaxLength(32)]
    public string VatTreatment { get; set; } = string.Empty;

    /// <summary>True when Stripe Tax charged the VAT of an EU country other than Italy (OSS).</summary>
    public bool OssApplied { get; set; }

    [MaxLength(2)]
    public string? CustomerCountry { get; set; }

    [MaxLength(2)]
    public string? TaxCountry { get; set; }

    [Column(TypeName = "decimal(7,4)")]
    public decimal? VatRatePercent { get; set; }

    [MaxLength(200)]
    public string? TaxabilityReasons { get; set; }

    /// <summary>VIES status of the customer's EU VAT id on Stripe at recording time (reverse charge only).</summary>
    [MaxLength(32)]
    public string? CustomerVatIdVerification { get; set; }

    [MaxLength(64)]
    public string? TaxReviewReason { get; set; }

    [Required, MaxLength(32)]
    public string SdiStatus { get; set; } = "manual_required";

    /// <summary>Id returned by the SDI provider, or the reference of an e-invoice issued by hand.</summary>
    [MaxLength(255)]
    public string? SdiTransmissionId { get; set; }

    [MaxLength(500)]
    public string? SdiError { get; set; }

    public DateTime? SdiStatusUpdatedAt { get; set; }

    public DateTime? SdiPreservationAttemptedAt { get; set; }
    public DateTime? SdiPreservedAt { get; set; }
    [MaxLength(200)] public string? SdiPreservationReceipt { get; set; }

    [MaxLength(1000)]
    public string? FatturaPaXmlUrl { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Org Org { get; set; } = null!;
}
