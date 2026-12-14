using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

public sealed class WhatsAppThread : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string BusinessNumber { get; set; } = string.Empty;
    public string ContactHash { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Recipient { get; set; } = string.Empty;
    public string PhoneNumberId { get; set; } = string.Empty;
    public DateTime LastInboundAt { get; set; }
    public DateTime LastMessageAt { get; set; }
    public bool NeedsReply { get; set; }
    public int UnreadCount { get; set; }
    public List<WhatsAppMessage> Messages { get; set; } = [];
}

public sealed class WhatsAppMessage : ITenantOwned
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid ThreadId { get; set; }
    public string? ProviderKey { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public OtaMessageDirection Direction { get; set; }
    public string Text { get; set; } = string.Empty;
    public DateTime SentAt { get; set; }
    public OtaMessageDeliveryState? DeliveryState { get; set; }
    public DateTime? ReadAt { get; set; }
    public string? MediaId { get; set; }
    public string? MediaKind { get; set; }
    public string? MediaMimeType { get; set; }
    public string? MediaFileName { get; set; }
    public string? MediaStorageKey { get; set; }
}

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
