using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Identity.Entities;

// Append-only: a row is never updated or deleted by the application. Each row links to the previous one of its organization
// (PreviousHash, EntryHash over the plain fields and the hash of the payload in clear), so a row changed or removed in the
// database breaks the chain that the register checks on every read and states in every export.
[Table("IdentityVerificationRegisterEntries")]
public class IdentityVerificationRegisterEntry : ITenantOwned
{
    public const int HashLength = 64;

    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public long Sequence { get; set; }

    public Guid BookingId { get; set; }

    public Guid PropertyId { get; set; }

    [Required, MaxLength(40)]
    public string Action { get; set; } = string.Empty;

    [MaxLength(40)]
    public string? Method { get; set; }

    [MaxLength(128)]
    public string? ActorUserId { get; set; }

    // Encrypted at rest: guest name, document data, note, evidence fingerprints and channels.
    [Required]
    public string PayloadJson { get; set; } = string.Empty;

    [Required, MaxLength(HashLength)]
    public string PayloadSha256 { get; set; } = string.Empty;

    [Required, MaxLength(HashLength)]
    public string PreviousHash { get; set; } = string.Empty;

    [Required, MaxLength(HashLength)]
    public string EntryHash { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }
}
