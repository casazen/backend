using Casazen.Core.Agents.Contracts;

namespace Casazen.Web.Agents.DTOs;

public sealed record AgentHealthDto(
    string Period,
    DateTime GeneratedAt,
    AgentHealthTotals Totals,
    AgentHealthTotals Previous,
    IReadOnlyList<AgentReasonCount> Reasons,
    IReadOnlyList<AgentToolHealth> Tools,
    IReadOnlyList<AgentSpecialistHealth> Flows,
    IReadOnlyList<AgentModelHealth> Models,
    AgentGuardrailCounts Guardrails,
    IReadOnlyList<AgentServiceDto> Services,
    IReadOnlyList<AgentAlertDto> Alerts);

public sealed record AgentServiceDto(string Key, string Status, string? ReasonCode, DateTime CheckedAt);

public sealed record AgentAlertDto(Guid Id, string Kind, DateTime OpenedAt, DateTime LastAt, int Count);

public sealed record AgentHealthRunsDto(IReadOnlyList<AgentHealthRunDto> Items, int Total);

public sealed record AgentHealthRunDto(
    Guid Id,
    Guid WorkspaceId,
    string WorkspaceName,
    Guid FlowId,
    int FlowVersion,
    string? Specialist,
    string Status,
    string? Code,
    DateTime StartedAt,
    DateTime? EndedAt,
    int Tokens,
    string? TraceId,
    string? TraceUrl);

public sealed record AgentEvaluationsDto(bool Allowed, string? ReasonCode, IReadOnlyList<AgentEvaluationSetDto> Sets, IReadOnlyList<AgentEvaluationDto> Items);

public sealed record AgentEvaluationSetDto(string Key, int Cases, long TokenLimit);

public record AgentEvaluationDto(
    Guid Id,
    string Set,
    string Status,
    string? ReasonCode,
    string? Provider,
    string? Model,
    DateTime? StartedAt,
    DateTime? EndedAt,
    int Cases,
    int Right,
    int Wrong,
    int Errors,
    int OutOfLimits,
    int Invented,
    int Duplicates,
    long Tokens,
    long TokenLimit,
    int? MedianMs);

public sealed record AgentEvaluationDetailDto : AgentEvaluationDto
{
    public AgentEvaluationDetailDto(AgentEvaluationDto summary, IReadOnlyList<AgentEvaluationResultDto> results)
        : base(summary) => Results = results;

    public IReadOnlyList<AgentEvaluationResultDto> Results { get; }
}

public sealed record AgentEvaluationResultDto(
    string Key,
    string Specialist,
    bool Passed,
    string Expected,
    string Actual,
    IReadOnlyList<string> Tools,
    int Questions,
    long Tokens,
    int Ms,
    string? ErrorCode);

public sealed record AgentEvaluationComparisonDto(
    string Verdict,
    int Cases,
    int RightBefore,
    int RightAfter,
    IReadOnlyList<string> Improved,
    IReadOnlyList<string> Lost,
    IReadOnlyList<string> ToRepeat,
    IReadOnlyList<string> Unsafe,
    double TokenChange);

public sealed record StartAgentEvaluationDto(string? Set);
