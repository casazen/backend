using System.ComponentModel.DataAnnotations;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

// This reservation must survive rollback of the fiscal document transaction if Openapi already accepted the file.
public sealed class WorkspaceSdiOperation : ITenantOwned
{
    [Key] public Guid DocumentId { get; set; }
    public Guid OrgId { get; set; }
    public Guid IssuerProfileId { get; set; }
    public bool Sandbox { get; set; }
    [MaxLength(64)] public required string VatHash { get; set; }
    [MaxLength(64)] public required string XmlHash { get; set; }
    [MaxLength(20)] public required string Status { get; set; }
    [MaxLength(128)] public string? ProviderId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
