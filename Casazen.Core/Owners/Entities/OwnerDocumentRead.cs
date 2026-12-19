using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Owners.Entities;

// The first time a portal user opened a version of a shared document. One row per user and version: a new version is «new» again.
[Table("OwnerDocumentReads")]
public class OwnerDocumentRead : ITenantOwned
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public Guid OwnerDocumentId { get; set; }

    public Guid OwnerDocumentVersionId { get; set; }

    public Guid OwnerUserId { get; set; }

    public DateTime ReadAt { get; set; }
}
