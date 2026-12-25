using System.Text.Json;

namespace Casazen.Web.Agents.DTOs;

// Context is what the page knows (intent, propertyId, bookingId): a hint and never an authority, the server looks every value up again.
public sealed record StartAgentRequestDto(string? Text, Guid? FlowId, IReadOnlyDictionary<string, string?>? Context);

public sealed record AnswerAgentRequestDto(string? Answer, string? QuestionId);

public sealed record ConfirmAgentRequestDto(string? Choice, string? Autonomy);

public sealed record AgentRequestStateDto(
    Guid Id,
    string Status,
    IReadOnlyList<AgentRequestMessageDto> Messages,
    AgentRequestQuestionDto? Question,
    AgentRequestProposalDto? Proposal,
    AgentRequestMatchDto? Match,
    AgentRequestGapDto? Gap,
    AgentTrialDto? Test,
    AgentRequestResultDto? Result);

public sealed record AgentRequestMessageDto(string From, string Text);

public sealed record AgentRequestQuestionDto(string Id, string Text, string Kind, IReadOnlyList<AgentRequestOptionDto> Options, bool AllowText);

public sealed record AgentRequestOptionDto(string Key, string Label, string? Detail);

public sealed record AgentRequestProposalDto(string Name, string Goal, IReadOnlyList<AgentRequestStepDto> Steps, IReadOnlyList<AgentRequestFactDto> Facts, JsonElement Definition);

public sealed record AgentRequestStepDto(string Kind, string Title, string? Detail);

public sealed record AgentRequestFactDto(string Label, string Value);

public sealed record AgentRequestMatchDto(Guid FlowId, string Name, string Before, string After);

public sealed record AgentRequestGapDto(string Title, string Detail, string? Alternative);

public sealed record AgentRequestResultDto(string Kind, Guid? FlowId, string? Url, string Label);
