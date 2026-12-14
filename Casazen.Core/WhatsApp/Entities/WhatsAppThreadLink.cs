using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

/// <summary>A context confirmed by the host. A contact can discuss several stays in one conversation.</summary>
public sealed class WhatsAppThreadLink : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid ThreadId { get; set; }
    public Guid? GuestId { get; set; }
    public Guid? BookingId { get; set; }
    public Guid? SupplierId { get; set; }
    public Guid? LeadId { get; set; }
}
