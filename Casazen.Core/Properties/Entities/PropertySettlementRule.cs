using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

/// <summary>
/// A row of «Percentuale Property Manager» of a property: for the channels it names and the stays whose reference day falls in its dates, how the gross of a
/// stay is split between the manager and the owner. The same fields an agency set in its previous PMS, so the move needs no new reasoning.
/// </summary>
[Table("PropertySettlementRules")]
public class PropertySettlementRule : ITenantOwned
{
    public const int ChannelsMaxLength = 200;
    public const int UserIdMaxLength = 255;

    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public Guid PropertyId { get; set; }

    [Required]
    [MaxLength(ChannelsMaxLength)]
    public string Channels { get; set; } = string.Empty;

    public DateOnly ValidFrom { get; set; }

    public DateOnly? ValidTo { get; set; }

    public SettlementDateReference DateReference { get; set; } = SettlementDateReference.Departure;

    [Column(TypeName = "decimal(8,4)")]
    public decimal ManagerPercent { get; set; }

    public int SortOrder { get; set; }
    public int Priority { get; set; }
    public int? MinNights { get; set; }
    public int? MaxNights { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal? MinimumFee { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal? MaximumFee { get; set; }

    public bool ApplyDocumentRouting { get; set; }

    public ManagerPercentBase PercentBase { get; set; } = ManagerPercentBase.StayOnly;

    public bool DeductChannelCommission { get; set; } = true;

    public bool DeductVat { get; set; }

    [Column(TypeName = "decimal(8,4)")]
    public decimal? StayVatPercent { get; set; }

    public SettlementParty CommissionsBorneBy { get; set; } = SettlementParty.PropertyManager;

    public SettlementTaxTreatment WithholdingOnCommissions { get; set; } = SettlementTaxTreatment.Include;

    public bool CedolareSecca { get; set; }

    public bool SplitFeesInReceipt { get; set; } = true;

    public SettlementDocumentTarget CleaningIn { get; set; } = SettlementDocumentTarget.PropertyManager;

    public SettlementDocumentTarget ExtrasIn { get; set; } = SettlementDocumentTarget.PropertyManager;

    public SettlementDocumentTarget TouristTaxIn { get; set; } = SettlementDocumentTarget.PropertyManager;

    public SettlementDocumentTarget CommissionsIn { get; set; } = SettlementDocumentTarget.PropertyManager;

    [Column(TypeName = "decimal(8,4)")]
    public decimal ChannelCommissionVatPercent { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    [MaxLength(UserIdMaxLength)]
    public string? UpdatedByUserId { get; set; }
}
