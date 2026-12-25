using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AgentWebhookTarget : ITenantOwned
{
    public const string KeyIndexName = "UIX_AgentWebhookTargets_OrgId_Key";
    public const int KeyMaxLength = 60;
    public const int HostMaxLength = 253;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public string Key { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;

    // Encrypted like the secret: the path of an address often carries a token.
    public string Url { get; set; } = string.Empty;

    public string Secret { get; set; } = string.Empty;
    public AgentWebhookTargetStatus Status { get; set; } = AgentWebhookTargetStatus.Pending;
    public string CreatedByUserId { get; set; } = string.Empty;
    public string? ConfirmedByUserId { get; set; }
    public DateTime? ConfirmedAt { get; set; }
    public bool IncludesGuests { get; set; }
    public string? GuestsConfirmedByUserId { get; set; }
    public DateTime? GuestsConfirmedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}
