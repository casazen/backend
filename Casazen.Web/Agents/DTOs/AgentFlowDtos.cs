using System.Text.Json;
using Casazen.Web.DTOs.Routines;

namespace Casazen.Web.Agents.DTOs;

public sealed record AgentLabelDto(string Kind, string Label);

public sealed record AgentPersonDto(string Id, string Name);

/// <summary><c>TokensPerCase</c> is the average of the finished cases of the last 30 days, <c>TokensThisMonth</c> what the flow used since the first of the month.</summary>
public sealed record AgentFlowStatsDto(int Done30d, int Total30d, int AskedYou30d, int Running, int? TokensPerCase = null, long TokensThisMonth = 0);

public record AgentFlowSummaryDto(
    Guid Id,
    string Name,
    string Goal,
    string Status,
    string Autonomy,
    IReadOnlyList<AgentLabelDto> StepKinds,
    int Version,
    AgentPersonDto CreatedBy,
    AgentPersonDto Owner,
    bool CanEdit,
    AgentLabelDto Trigger,
    AgentFlowStatsDto Stats,
    Guid? RoutineId,
    string? Builtin,
    bool UsesAi,
    DateTime UpdatedAt);

public sealed record AgentFlowDetailDto(AgentFlowSummaryDto Summary) : AgentFlowSummaryDto(Summary)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public AgentFlowSummaryDto Summary { get; } = Summary;

    public required JsonElement Definition { get; init; }

    public required IReadOnlyList<AgentFlowStepDto> Steps { get; init; }

    public required AgentFlowLimitsDto Limits { get; init; }

    public required IReadOnlyList<string> Asks { get; init; }

    public required IReadOnlyList<Guid>? PropertyIds { get; init; }

    public required IReadOnlyList<AgentFlowVersionDto> Versions { get; init; }

    public required IReadOnlyList<AgentFlowScriptDto> Scripts { get; init; }

    public required IReadOnlyList<AgentFlowWebhookDto> Webhooks { get; init; }

    public required RoutineDto? Routine { get; init; }

    public required AgentNoticeDto? Notice { get; init; }
}

public sealed record AgentFlowStepDto(string Key, string Kind, string Title, string? Detail, string? AgentName, IReadOnlyList<string> Tools, string Status);

public sealed record AgentFlowLimitsDto(decimal? MaxAmount, string Currency, int MaxSteps, int MaxTokens);

public sealed record AgentFlowVersionDto(int Number, bool Active, string? Reason, string? Author, DateTime CreatedAt, bool CanRestore);

public sealed record AgentFlowScriptDto(string StepKey, string Explanation, IReadOnlyList<string> Reads, IReadOnlyList<string> Changes);

public sealed record AgentFlowWebhookDto(string StepKey, string Host, bool Confirmed, bool IncludesGuests);

public sealed record AgentNoticeDto(
    Guid Id, Guid FlowId, string FlowName, string Text, IReadOnlyList<AgentNoticeItemDto> Items, int FromVersion, int ToVersion, string Status, DateTime CreatedAt,
    AgentPersonDto? PreviousOwner);

public sealed record AgentNoticeItemDto(string Title, string Detail);

public sealed record CreateAgentFlowDto(string? Name, string? Goal, JsonElement Definition, string? Autonomy, IReadOnlyList<Guid>? PropertyIds);

/// <summary>For the amount and the houses «not there» and <c>null</c> are two different things: leave them as they are, or no limit and every house.</summary>
public sealed record UpdateAgentFlowDto(string? Name, string? Autonomy, JsonElement MaxAmount, JsonElement PropertyIds, string? OwnerId);

public sealed record CreateAgentFlowVersionDto(JsonElement Definition, string? Reason, int BaseVersion);

public sealed record RestoreAgentFlowDto(int Version);

public sealed record DuplicateAgentFlowDto(string? Name);

public sealed record TryAgentFlowDto(Guid? SubjectId);

public sealed record RunAgentFlowDto(string? SubjectType, Guid SubjectId);

public sealed record AgentTrialDto(IReadOnlyList<AgentTrialCaseDto> Cases, AgentTrialSummaryDto Summary);

public sealed record AgentTrialCaseDto(string Label, string Outcome, string Detail);

public sealed record AgentTrialSummaryDto(int Ok, int Ask, int Fail);
