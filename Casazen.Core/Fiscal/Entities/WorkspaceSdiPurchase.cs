using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

// A paid SDI subscription belongs to a VAT identity, not to the Agency's base plan or apartment count.
[Table("WorkspaceSdiPurchases")]
public sealed class WorkspaceSdiPurchase : ITenantOwned
{
    [Key] public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid IssuerProfileId { get; set; }
    public bool Sandbox { get; set; }
    [MaxLength(64)] public required string VatHash { get; set; }
    [MaxLength(15)] public required string Kind { get; set; }
    [MaxLength(15)] public string? Plan { get; set; }
    [MaxLength(255)] public required string PriceId { get; set; }
    [MaxLength(255)] public required string CustomerId { get; set; }
    [MaxLength(255)] public required string SessionId { get; set; }
    [MaxLength(255)] public string? SubscriptionId { get; set; }
    [MaxLength(255)] public string? PaymentIntentId { get; set; }
    [MaxLength(32)] public string Status { get; set; } = "open";
    public long UnitAmount { get; set; }
    public int Documents { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? PaidAt { get; set; }
    public DateTime? CurrentPeriodEnd { get; set; }
}
