using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

[Table("TrustedSuppliers")]
public class TrustedSupplier : ITenantOwned
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }
    public virtual Org Org { get; set; } = null!;

    [ForeignKey("SupplierOrg")]
    public Guid SupplierOrgId { get; set; }
    public virtual Org SupplierOrg { get; set; } = null!;

    public List<Guid> AssignedPropertyIds { get; set; } = new();

    public int Priority { get; set; }

    public bool VisibleInMarketplace { get; set; }

    // Null preserves the existing supplier-side automatic acceptance rules.
    public bool? AutoAcceptEnabled { get; set; }

    public bool? HostOrigin { get; set; }

    // The agency's admins may work in the supplier's portal for it (Features:SupplierDelegatedAccess): services, agenda and the
    // agency's own requests, never the supplier's other customers, billing or money.
    public bool DelegatedAccessEnabled { get; set; }

    public DateTime? DelegatedAccessChangedAt { get; set; }

    public DateTime? RemovedAt { get; set; }

    [Required]
    public DateTime CreatedAt { get; set; }
}
