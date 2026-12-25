using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

public class AgentRun : ITenantOwned
{
    public const string ActiveSubjectIndexName = "UIX_AgentRuns_FlowId_Subject_Active";
    public const string TriggerIndexName = "UIX_AgentRuns_FlowId_TriggerKey";
    public const int SubjectTypeMaxLength = 40;
    public const int TriggerKeyMaxLength = 200;
    public const int CodeMaxLength = 80;
    public const int UserIdMaxLength = 255;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid FlowId { get; set; }
    public Guid FlowVersionId { get; set; }
    public int FlowVersionNumber { get; set; }
    public string SubjectType { get; set; } = string.Empty;
    public Guid SubjectId { get; set; }
    public Guid? PropertyId { get; set; }
    public Guid? BookingId { get; set; }
    public AgentRunStatus Status { get; set; } = AgentRunStatus.Running;
    public string? StatusCode { get; set; }
    public AgentTriggerKind TriggerKind { get; set; }

    // The event, the hour or the request that opened the run: delivered twice, it opens one run even when the first is already closed.
    public string TriggerKey { get; set; } = string.Empty;

    public string OwnerUserId { get; set; } = string.Empty;
    public string? TakenOverByUserId { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public DateTime Deadline { get; set; }
    public DateTime? NextStepAt { get; set; }
    public int StepsUsed { get; set; }
    public int TokensUsed { get; set; }
    public int AiDecisions { get; set; }
    public int IdleSteps { get; set; }
    public bool DryRun { get; set; }
    public string StateJson { get; set; } = "{}";
    public uint RowVersion { get; set; }

    public bool IsActive => Status is AgentRunStatus.Running or AgentRunStatus.Waiting or AgentRunStatus.WaitingPerson;
}
