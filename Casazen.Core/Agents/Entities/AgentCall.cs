using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Agents.Entities;

/// <summary>One call to a model, a tool, a script or a webhook: how it went and how long it took, never what was said in it.</summary>
public class AgentCall : ITenantOwned
{
    public const int NameMaxLength = 120;
    public const int CodeMaxLength = 80;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public Guid? RunId { get; set; }
    public AgentCallKind Kind { get; set; }
    public string? Tool { get; set; }
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public AgentStepOutcome Outcome { get; set; }
    public string? ReasonCode { get; set; }
    public int Tokens { get; set; }
    public int DurationMs { get; set; }
    public DateTime At { get; set; }
}
