using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AgentMemory : ITenantOwned
{
    public const string ActiveKeyIndexName = "UIX_AgentMemories_OrgId_Scope_Subject_Key_Active";
    public const int KeyMaxLength = 160;
    public const int SubjectTypeMaxLength = 40;
    public const int ReferenceMaxLength = 120;
    public const int UserIdMaxLength = 255;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public AgentMemoryScope Scope { get; set; }
    public string? SubjectType { get; set; }
    public Guid? SubjectId { get; set; }
    public Guid? PropertyId { get; set; }
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public AgentMemorySource Source { get; set; }
    public string? SourceReference { get; set; }
    public AgentMemoryTrust Trust { get; set; }
    public AgentMemoryStatus Status { get; set; } = AgentMemoryStatus.Proposed;
    public int Occurrences { get; set; } = 1;
    public string? CreatedByUserId { get; set; }
    public string? DecidedByUserId { get; set; }
    public DateTime? DecidedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
