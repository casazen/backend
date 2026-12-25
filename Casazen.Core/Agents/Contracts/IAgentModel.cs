using System.Text.Json;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Agents.Contracts;

public interface IAgentModel
{
    Task<AgentModelReply> DecideAsync(AgentModelRequest request, CancellationToken ct);
}

public sealed record AgentModelRequest(Guid OrgId, string System, IReadOnlyList<AgentModelMessage> Messages, IReadOnlyList<AgentToolDescriptor> Tools, string? ResponseSchema, AiModelTier Tier, int MaxOutputTokens, string Purpose);

public sealed record AgentModelMessage(AgentModelRole Role, string Content, string? ToolCallId = null, string? ToolName = null, string? ToolArguments = null);

public enum AgentModelRole
{
    User,
    Assistant,
    Tool,
}

public sealed record AgentModelReply(AgentModelReplyKind Kind, string? Text, string? ToolName, string? ToolCallId, JsonElement? Arguments, int PromptTokens, int CompletionTokens, bool ProviderConfigured);

public enum AgentModelReplyKind
{
    Text,
    ToolCall,
    Structured,
    OutOfCredit,
    Unavailable,
}
