using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Multitenancy;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Core.Entities;

[Index(nameof(OrgId), nameof(Language), nameof(Name), IsUnique = true)]
public class MarketingTemplate : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    [MaxLength(8)] public string Language { get; set; } = string.Empty;
    [MaxLength(120)] public string Name { get; set; } = string.Empty;
    [MaxLength(40)] public string Theme { get; set; } = string.Empty;
    [Column(TypeName = "jsonb")]
    public string ContentJson { get; set; } = "{}";
    // ai, manual or copy (of a preset template, named by BasedOn).
    [MaxLength(20)] public string Source { get; set; } = string.Empty;
    [MaxLength(1000)] public string? Prompt { get; set; }
    [MaxLength(80)] public string? BasedOn { get; set; }
    public int Revision { get; set; }
    [MaxLength(128)] public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}
