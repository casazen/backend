using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Multitenancy;
using Casazen.Core.Pricing.Enums;

namespace Casazen.Core.Pricing.Entities;

[Table("RevenuePeriods")]
public class RevenuePeriod : ITenantOwned
{
    public const int NameMaxLength = 80;

    public const int MaxDays = 366;

    public const int MaxPerOrg = 60;

    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    [Required]
    [MaxLength(NameMaxLength)]
    public string Name { get; set; } = string.Empty;

    public DateOnly FromDate { get; set; }

    public DateOnly ToDate { get; set; }

    public RevenueDemand Demand { get; set; }

    // Kept apart from the list of houses: a period for some houses whose houses were all deleted must not become a period for every house.
    public bool AllProperties { get; set; } = true;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public virtual ICollection<RevenuePeriodProperty> Properties { get; set; } = [];
}
