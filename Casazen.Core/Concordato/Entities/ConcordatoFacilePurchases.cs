using System.ComponentModel.DataAnnotations.Schema;
using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

[Table("ConcordatoFacilePurchases")]
public class ConcordatoFacilePurchase : ITenantOwned
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }
    public virtual Org Org { get; set; } = null!;

    public Guid LeaseContractId { get; set; }
    public virtual LeaseContract LeaseContract { get; set; } = null!;

    /// <summary>Stripe checkout session ID for idempotency.</summary>
    [Required, MaxLength(255)]
    public string StripeCheckoutSessionId { get; set; } = string.Empty;

    [MaxLength(255)]
    public string? StripePaymentIntentId { get; set; }

    public int AmountCents { get; set; }

    [Required, MaxLength(3)]
    public string Currency { get; set; } = string.Empty;

    public ConcordatoFacilePurchaseStatus Status { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? PaidAt { get; set; }

    public DateTime? RefundedAt { get; set; }
}

[Table("ConcordatoFacileGifts")]
public class ConcordatoFacileGift : ITenantOwned
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }
    public virtual Org Org { get; set; } = null!;

    [Required, MaxLength(255)]
    public string GrantedBySubscriptionId { get; set; } = string.Empty;

    public DateTime GrantedAt { get; set; } = DateTime.UtcNow;

    public DateTime? ConsumedAt { get; set; }

    public Guid? ConsumedForLeaseId { get; set; }
    public virtual LeaseContract? ConsumedForLease { get; set; }

    public ConcordatoFacileGiftStatus Status { get; set; }
}
