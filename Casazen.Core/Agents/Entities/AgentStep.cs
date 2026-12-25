using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AgentStep : ITenantOwned
{
    public const string NumberIndexName = "UIX_AgentSteps_RunId_Number";
    public const string KeyIndexName = "IX_AgentSteps_OrgId_IdempotencyKey";
    public const int StepKeyMaxLength = 60;
    public const int AgentNameMaxLength = 80;
    public const int ToolMaxLength = 120;
    public const int CodeMaxLength = 80;
    public const int KeyMaxLength = 160;
    public const int HashLength = 64;
    public const int TraceIdLength = 32;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid RunId { get; set; }
    public int Number { get; set; }
    public string StepKey { get; set; } = string.Empty;
    public AgentStepKind Kind { get; set; }
    public string? AgentName { get; set; }
    public string? Tool { get; set; }
    public int? ToolVersion { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? InputHash { get; set; }
    public string? InputJson { get; set; }

    // No outcome while the action is under way: after a restart the same number, with the same key and input, is finished first.
    public AgentStepOutcome? Outcome { get; set; }

    public string? ReasonCode { get; set; }
    public string? OutputJson { get; set; }
    public string? DetailJson { get; set; }
    public string? EvidenceJson { get; set; }
    public int Tokens { get; set; }
    public int Attempts { get; set; } = 1;
    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? TraceId { get; set; }
}
