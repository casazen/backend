using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AgentTrigger : ITenantOwned
{
    public const string PublicKeyIndexName = "UIX_AgentTriggers_PublicKey";
    public const int EventMaxLength = 60;
    public const int PublicKeyMaxLength = 64;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid FlowId { get; set; }
    public AgentTriggerKind Kind { get; set; }
    public string? EventType { get; set; }
    public int? OffsetHours { get; set; }
    public int[] Days { get; set; } = [];
    public TimeOnly? Time { get; set; }
    public string? PublicKey { get; set; }
    public string? Secret { get; set; }
    public DateTime? RevokedAt { get; set; }
    public DateTime? NextFireAt { get; set; }
    public DateTime? LastFiredAt { get; set; }
    public DateTime CreatedAt { get; set; }
}
