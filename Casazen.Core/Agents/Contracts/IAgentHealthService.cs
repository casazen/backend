using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Contracts;

/// <summary>How the agents are doing on the whole platform, for the staff: codes, technical names and numbers. No word of a customer, a guest or the AI is in it.</summary>
public interface IAgentHealthService
{
    Task<AgentHealth> GetAsync(AgentHealthPeriod period, CancellationToken ct);

    Task<AgentHealthRuns> RunsAsync(AgentRunSelection? selection, AgentHealthPeriod period, int page, int pageSize, CancellationToken ct);

    /// <summary><c>null</c> when there is no such flow.</summary>
    Task<IReadOnlyList<AgentVersionHealth>?> VersionsAsync(Guid flowId, CancellationToken ct);

    Task<int> StuckAsync(CancellationToken ct);
}

public sealed record AgentHealth(
    AgentHealthPeriod Period,
    DateTime GeneratedAt,
    AgentHealthTotals Totals,
    AgentHealthTotals Previous,
    IReadOnlyList<AgentReasonCount> Reasons,
    IReadOnlyList<AgentToolHealth> Tools,
    IReadOnlyList<AgentSpecialistHealth> Flows,
    IReadOnlyList<AgentModelHealth> Models,
    AgentGuardrailCounts Guardrails,
    IReadOnlyList<AgentServiceHealth> Services,
    IReadOnlyList<AgentAlertView> Alerts);

public sealed record AgentHealthTotals(int Runs, int Alone, int WithPerson, int Failed, int Stuck, int Running, long Tokens, int AiDecisions, double? MedianMinutes);

public sealed record AgentReasonCount(string Code, int Count);

public sealed record AgentToolHealth(string Tool, int Calls, int Failures, int? MedianMs, int? P95Ms);

public sealed record AgentSpecialistHealth(string Specialist, int Runs, int Alone, int WithPerson, int Failed, long TokensPerRun, double? MedianMinutes);

public sealed record AgentModelHealth(string Provider, string Model, int Calls, long Tokens, int Errors, int? MedianMs, int? P95Ms);

public sealed record AgentGuardrailCounts(int OutOfLimits, int Blocked, int InvalidAnswers, int UnknownTools);

public sealed record AgentServiceHealth(string Key, AgentServiceStatus Status, string? ReasonCode, DateTime CheckedAt);

public sealed record AgentAlertView(Guid Id, AgentAlertKind Kind, DateTime OpenedAt, DateTime LastAt, int Count);

public sealed record AgentHealthRuns(IReadOnlyList<AgentHealthRun> Items, int Total);

public sealed record AgentHealthRun(
    Guid Id,
    Guid WorkspaceId,
    string WorkspaceName,
    Guid FlowId,
    int FlowVersion,
    string? Specialist,
    AgentRunStatus Status,
    string? Code,
    DateTime StartedAt,
    DateTime? EndedAt,
    int Tokens,
    string? TraceId,
    string? TraceUrl);

public sealed record AgentVersionHealth(int Number, bool Active, int Runs, int Alone, int WithPerson, int Failed, long TokensPerRun, double? MedianMinutes, DateTime Since);
