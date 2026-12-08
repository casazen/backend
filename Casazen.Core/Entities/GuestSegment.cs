using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

[Table("GuestSegments")]
public class GuestSegment : ITenantOwned
{
    public const int NameMaxLength = 200;

    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    [Required]
    [MaxLength(NameMaxLength)]
    public string Name { get; set; } = string.Empty;

    [Required]
    [Column(TypeName = "jsonb")]
    public string ConditionJson { get; set; } = string.Empty;

    // A group the system keeps up to date from the stays (recent guests, families, one property...): one per key and org, never edited by hand.
    [MaxLength(80)]
    public string? SystemKey { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
