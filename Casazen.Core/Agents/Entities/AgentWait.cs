using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AgentWait : ITenantOwned
{
    public const string OpenIndexName = "UIX_AgentWaits_RunId_Open";
    public const int CodeMaxLength = 80;
    public const int EventMaxLength = 60;
    public const int StepKeyMaxLength = 60;
    public const int OptionMaxLength = 40;
    public const int UserIdMaxLength = 255;
    public const int ToolMaxLength = 120;
    public const int HashLength = 64;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid RunId { get; set; }
    public string StepKey { get; set; } = string.Empty;
    public AgentWaitKind Kind { get; set; }
    public string Code { get; set; } = string.Empty;
    public string? EventType { get; set; }
    public Guid? EventEntityId { get; set; }
    public DateTime? WakeAt { get; set; }
    public DateTime? Deadline { get; set; }
    public string? QuestionJson { get; set; }
    // The yes is worth for this tool, this input and up to this amount: an executor cannot ask for one thing and do another.
    public string? Tool { get; set; }

    public string? InputHash { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public Guid? ApprovalItemId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public string? ResolutionCode { get; set; }
    public string? ResolvedByUserId { get; set; }
    public string? Option { get; set; }
    public string? ValueJson { get; set; }
    public uint RowVersion { get; set; }
}
