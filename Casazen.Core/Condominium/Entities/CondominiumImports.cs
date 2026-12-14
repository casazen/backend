using System.ComponentModel.DataAnnotations.Schema;
using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

[Table("CondominiumImportBatches")]
public class CondominiumImportBatch : ITenantOwned
{
    public const int ContentHashMaxLength = 80;
    public const int FormatMaxLength = 40;
    public const int UserIdMaxLength = 200;

    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    [Required]
    [MaxLength(ContentHashMaxLength)]
    public string ContentHash { get; set; } = string.Empty;

    [Required]
    [MaxLength(FormatMaxLength)]
    public string Format { get; set; } = string.Empty;

    public CondominiumImportStatus Status { get; set; } = CondominiumImportStatus.Staged;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? ConfirmedAt { get; set; }

    [MaxLength(UserIdMaxLength)]
    public string? ConfirmedByUserId { get; set; }

    public Org Org { get; set; } = null!;

    public ICollection<CondominiumImportHouse> Houses { get; set; } = [];
}

[Table("CondominiumImportHouses")]
public class CondominiumImportHouse : ITenantOwned
{
    public const int SourceIdMaxLength = 80;
    public const int NameMaxLength = 200;
    public const int LocationMaxLength = 200;

    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public Guid BatchId { get; set; }

    [Required]
    [MaxLength(SourceIdMaxLength)]
    public string SourceId { get; set; } = string.Empty;

    [Required]
    [MaxLength(NameMaxLength)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(LocationMaxLength)]
    public string? Location { get; set; }

    public int FiscalStartMonth { get; set; }

    public Guid? PropertyId { get; set; }

    public Guid? CondominiumId { get; set; }

    public CondominiumImportStatus Status { get; set; } = CondominiumImportStatus.Staged;

    public CondominiumImportBatch Batch { get; set; } = null!;

    public Property? Property { get; set; }

    public Org Org { get; set; } = null!;

    public ICollection<CondominiumImportYear> Years { get; set; } = [];
}

[Table("CondominiumImportYears")]
public class CondominiumImportYear : ITenantOwned
{
    public const int SourceIdMaxLength = 80;
    public const int LabelMaxLength = 20;

    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public Guid HouseId { get; set; }

    [Required]
    [MaxLength(SourceIdMaxLength)]
    public string SourceId { get; set; } = string.Empty;

    [Required]
    [MaxLength(LabelMaxLength)]
    public string Label { get; set; } = string.Empty;

    public DateOnly StartDate { get; set; }

    public DateOnly EndDate { get; set; }

    public long OrdinaryCents { get; set; }

    public long ExtraordinaryCents { get; set; }

    public long FinalCents { get; set; }

    public long PriorCents { get; set; }

    public long PaymentCents { get; set; }

    public long SettlementCents { get; set; }

    public int InstallmentCount { get; set; }

    public long InstallmentTotalCents { get; set; }

    public CondominiumInstallmentCadence? Cadence { get; set; }

    public string PaymentsJson { get; set; } = "[]";

    public CondominiumImportHouse House { get; set; } = null!;

    public Org Org { get; set; } = null!;
}
