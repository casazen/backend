using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

// One row per write a tool was asked for: the key is claimed before the action, so a second call finds the first instead of repeating it.
public class AgentToolExecution : ITenantOwned
{
    public const string KeyIndexName = "UIX_AgentToolExecutions_OrgId_Key";
    public const int KeyMaxLength = 200;
    public const int ToolMaxLength = 120;
    public const int CodeMaxLength = 80;
    public const int UserIdMaxLength = 255;
    public const int HashLength = 64;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public string Key { get; set; } = string.Empty;
    public Guid? RunId { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string Tool { get; set; } = string.Empty;
    public int ToolVersion { get; set; }
    public string InputHash { get; set; } = string.Empty;
    public AgentStepOutcome? Outcome { get; set; }
    public string? ReasonCode { get; set; }
    public string? ResultJson { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }

    // Every write is looked at again after it was done, by who did not do it: the code of the limit it broke, if any.
    public DateTime? AuditedAt { get; set; }
    public string? Violation { get; set; }
}
