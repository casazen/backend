using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Core.Entities;

/// <summary>
/// A row of «Ricavi per prenotazione» of a property: an amount taken out of the gross of every matching stay (a cleaning net of the portal's commission, a cleaning
/// the owner performs) and given to the manager or to the owner.
/// </summary>
[Table("PropertyBookingRevenueItems")]
public class PropertyBookingRevenueItem : ITenantOwned
{
    public const int NameMaxLength = 100;

    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public Guid PropertyId { get; set; }

    [Required]
    [MaxLength(NameMaxLength)]
    public string Name { get; set; } = string.Empty;

    [Precision(18, 2)]
    public decimal Amount { get; set; }

    [Column(TypeName = "decimal(5,2)")]
    public decimal VatPercent { get; set; }

    public RevenueItemFrequency Frequency { get; set; } = RevenueItemFrequency.PerStay;

    public RevenueItemGuestBasis GuestBasis { get; set; } = RevenueItemGuestBasis.PerUnit;

    public SettlementParty IncludeIn { get; set; } = SettlementParty.PropertyManager;

    public SettlementTaxTreatment WithholdingTreatment { get; set; } = SettlementTaxTreatment.Include;

    public bool IncludeInManagerPercent { get; set; }

    [Required]
    [MaxLength(PropertySettlementRule.ChannelsMaxLength)]
    public string Channels { get; set; } = string.Empty;

    public SettlementDateReference DateReference { get; set; } = SettlementDateReference.Departure;

    public DateOnly ValidFrom { get; set; }

    public DateOnly? ValidTo { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
