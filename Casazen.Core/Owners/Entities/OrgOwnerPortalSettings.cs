using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Entities;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Owners.Entities;

[Table("OrgOwnerPortalSettings")]
public class OrgOwnerPortalSettings : ITenantOwned
{
    public const int LanguageMaxLength = 2;

    public const int UserIdMaxLength = 255;

    [Key]
    public Guid OrgId { get; set; }
    public virtual Org Org { get; set; } = null!;

    public bool ShowBookings { get; set; } = true;

    public bool ShowStatements { get; set; } = true;

    public bool ShowDocuments { get; set; } = true;

    public bool AllowMessages { get; set; } = true;

    [Required]
    [MaxLength(LanguageMaxLength)]
    public string DefaultLanguage { get; set; } = "it";

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    [MaxLength(UserIdMaxLength)]
    public string? UpdatedByUserId { get; set; }
}
