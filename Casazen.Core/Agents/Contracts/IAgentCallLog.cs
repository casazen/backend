using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Contracts;

/// <summary>Where the calls to models, tools, scripts and webhooks leave how they went. It never fails: a call that cannot be written is lost, not the work it belongs to.</summary>
public interface IAgentCallLog
{
    Task RecordAsync(AgentCallRecord call);
}

public sealed record AgentCallRecord(Guid OrgId, AgentCallKind Kind, AgentStepOutcome Outcome, string? ReasonCode, TimeSpan Duration)
{
    public Guid? RunId { get; init; }

    public string? Tool { get; init; }

    public string? Provider { get; init; }

    public string? Model { get; init; }

    public long Tokens { get; init; }
}
