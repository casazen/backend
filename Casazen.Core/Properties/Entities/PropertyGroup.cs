using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Entities;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Properties.Entities;

[Table("PropertyGroups")]
public class PropertyGroup : ITenantOwned
{
    public const int NameMaxLength = 60;

    public const int ColorLength = 7;

    public const string NameIndexName = "UIX_PropertyGroups_OrgId_Name";

    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }
    public virtual Org Org { get; set; } = null!;

    [Required]
    [MaxLength(NameMaxLength)]
    public string Name { get; set; } = string.Empty;

    [Required]
    [MaxLength(ColorLength)]
    public string Color { get; set; } = string.Empty;

    public int SortOrder { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
