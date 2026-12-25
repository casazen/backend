using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AgentLesson : ITenantOwned
{
    public const string SignatureIndexName = "IX_AgentLessons_OrgId_FlowId_Signature";
    public const int SignatureLength = 64;
    public const int ToolMaxLength = 120;
    public const int ConditionMaxLength = 120;

    // A lesson, and the cases tried with it, are worth something while the people and the habits they speak of are still those.
    public const int RetentionDays = 365;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid? FlowId { get; set; }
    public Guid? RunId { get; set; }
    public AgentErrorKind Kind { get; set; }
    public string? Tool { get; set; }
    public string? Condition { get; set; }
    public string Cause { get; set; } = string.Empty;
    public string Fix { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public AgentLessonStatus Status { get; set; } = AgentLessonStatus.Open;
    public DateTime CreatedAt { get; set; }
}
