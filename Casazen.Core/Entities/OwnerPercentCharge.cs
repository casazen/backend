using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Core.Entities;

/// <summary>
/// A row of «Addebiti mensili automatici in percentuale - Proprietario» of a property: a percentage of each matching stay charged to the owner in the month of the
/// stay (the portals' commission, the manager's), with its VAT. The rows are computed in <see cref="SortOrder"/>: «Pernottamento (commissioni escluse)» is the
/// stay less the portal's commission and less the taxable amount of the rows before.
/// </summary>
[Table("OwnerPercentCharges")]
public class OwnerPercentCharge : ITenantOwned
{
    public const int DescriptionMaxLength = 200;
    public const int AccountMaxLength = 100;

    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public Guid PropertyId { get; set; }

    [Required]
    [MaxLength(DescriptionMaxLength)]
    public string Description { get; set; } = string.Empty;

    [Column(TypeName = "decimal(8,4)")]
    public decimal Percent { get; set; }

    public PercentChargeBasis Basis { get; set; }

    public bool OnStay { get; set; } = true;

    public bool OnCommissions { get; set; } = true;

    public bool OnCleaning { get; set; }

    [Column(TypeName = "decimal(8,4)")]
    public decimal VatPercent { get; set; }

    public bool PercentIncludesVat { get; set; }

    [Precision(18, 2)]
    public decimal? AmountPerBooking { get; set; }

    [MaxLength(AccountMaxLength)]
    public string? Account { get; set; }

    [Required]
    [MaxLength(PropertySettlementRule.ChannelsMaxLength)]
    public string Channels { get; set; } = string.Empty;

    public SettlementDateReference DateReference { get; set; } = SettlementDateReference.Departure;

    public DateOnly ValidFrom { get; set; }

    public DateOnly? ValidTo { get; set; }

    public int SortOrder { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
