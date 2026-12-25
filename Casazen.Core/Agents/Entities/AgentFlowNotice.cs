using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AgentFlowNotice : ITenantOwned
{
    public const string UserIndexName = "IX_AgentFlowNotices_OrgId_UserId_SeenAt";
    public const int UserIdMaxLength = 255;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid FlowId { get; set; }
    public int FromVersion { get; set; }
    public int ToVersion { get; set; }
    public string ItemsJson { get; set; } = "[]";
    public string UserId { get; set; } = string.Empty;
    public AgentFlowNoticeStatus Status { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? SeenAt { get; set; }
}
