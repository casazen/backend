using System.Text.Json;
using System.Text.Json.Serialization;

namespace Casazen.Web.Agents.DTOs;

public sealed record AgentOverviewDto(IReadOnlyList<AgentRunSummaryDto> Questions, AgentCountsDto Counts);

public sealed record AgentCountsDto(int Flows, int RunsToday, int MemoryToConfirm, int Suggestions);

public sealed record AgentSubjectDto(string Type, Guid Id, string Label);

public record AgentRunSummaryDto(
    Guid Id,
    Guid FlowId,
    string FlowName,
    AgentSubjectDto Subject,
    string Status,
    DateTime StartedAt,
    DateTime? EndedAt,
    DateTime Deadline,
    int Tokens,
    AgentQuestionDto? Question,
    AgentRunAssigneeDto? Assignee);

public sealed record AgentRunAssigneeDto(string? Name, bool IsMe);

public sealed record AgentRunDetailDto(AgentRunSummaryDto Summary) : AgentRunSummaryDto(Summary)
{
    [JsonIgnore]
    public AgentRunSummaryDto Summary { get; } = Summary;

    public required string Goal { get; init; }

    public required IReadOnlyList<AgentRunCheckDto> Checks { get; init; }

    public required IReadOnlyList<AgentRunStepDto> Steps { get; init; }

    public required int Version { get; init; }

    public required bool CanResume { get; init; }

    public required bool CanCancel { get; init; }
}

public sealed record AgentQuestionDto(
    Guid Id, string Code, string Title, string? Detail, DateTime? Deadline, IReadOnlyList<AgentQuestionOptionDto> Options, AgentQuestionInputDto? Input, bool CanAnswer);

public sealed record AgentQuestionOptionDto(string Key, string Label, bool Primary);

public sealed record AgentQuestionInputDto(string Kind, JsonElement? Value, string? Currency);

public sealed record AgentRunCheckDto(string Code, string Label, bool? Ok);

public sealed record AgentRunStepDto(
    int Number, string Kind, string? Actor, string Title, string? Detail, string Outcome, DateTime At, IReadOnlyList<AgentProofDto> Proof);

public sealed record AgentProofDto(string Kind, string Url);

public sealed record AnswerAgentRunDto(Guid WaitId, string? Option, JsonElement? Value, string? Reason = null);
