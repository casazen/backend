using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AgentRequest : ITenantOwned
{
    public const string UserIndexName = "IX_AgentRequests_OrgId_UserId_CreatedAt";
    public const int UserIdMaxLength = 255;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string StateJson { get; set; } = "{}";
    public AgentRequestStatus Status { get; set; } = AgentRequestStatus.Asking;
    public Guid? FlowId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public uint RowVersion { get; set; }
}
