using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

/// <summary>
/// The commission a portal keeps on the stays of one property when the reservation does not bring it (Booking.com takes 18% instead of 15% in some cities): it
/// wins over the agency's rule of the channel.
/// </summary>
[Table("PropertyChannelCommissions")]
public class PropertyChannelCommission : ITenantOwned
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public Guid PropertyId { get; set; }

    public SettlementChannel Channel { get; set; }

    [Column(TypeName = "decimal(5,2)")]
    public decimal Percent { get; set; }

    public DateOnly ValidFrom { get; set; }

    public DateOnly? ValidTo { get; set; }

    public DateTime CreatedAt { get; set; }
}
