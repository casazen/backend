using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

/// <summary>
/// Where a contact was given: by a guest (of a booking) or at a property (its welcome page, a list imported for it). Exactly one of the two.
/// A host limited to some properties sees a contact only when one of its sources is a guest with a booking it reaches or a property it
/// reaches, so the address a person left at another house of the org stays out of its CRM.
/// </summary>
[Table("GuestContactSources")]
public class GuestContactSource : ITenantOwned
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public Guid GuestContactId { get; set; }

    public Guid? GuestId { get; set; }

    public Guid? PropertyId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
