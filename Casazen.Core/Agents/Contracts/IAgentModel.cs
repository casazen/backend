using System.Text.Json;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Agents.Contracts;

public interface IAgentModel
{
    Task<AgentModelReply> DecideAsync(AgentModelRequest request, CancellationToken ct);
}

public sealed record AgentModelRequest(Guid OrgId, string System, IReadOnlyList<AgentModelMessage> Messages, IReadOnlyList<AgentToolDescriptor> Tools, string? ResponseSchema, AiModelTier Tier, int MaxOutputTokens, string Purpose)
{
    /// <summary>
    /// The answer in the short notation of <see cref="AgentJsonSchema.Outline"/>, which the model reads in the place of the schema. With it <see cref="System"/> comes last: what is the
    /// same for everybody opens the request, and a provider that keeps the beginning of the requests in a cache does not read it again.
    /// </summary>
    public string? ResponseOutline { get; init; }

    /// <summary>How many times the provider may be asked, corrections included.</summary>
    public int MaxCalls { get; init; } = 2;

    /// <summary>What the call is for, in the log: codes only.</summary>
    public AgentModelCallLabel? Label { get; init; }

    /// <summary>Small models often answer with the right words and without the form that was asked for: here is when those words are enough.</summary>
    public AgentPlainWords PlainWords { get; init; }
}

public enum AgentPlainWords
{
    None,

    /// <summary>Only a question to the person.</summary>
    Questions,
    Any,
}

/// <param name="Subject">The request or the run the call belongs to.</param>
/// <param name="Stage">What is asked, for example <c>understand</c>.</param>
/// <param name="Round">The first, or the one that corrects it.</param>
public sealed record AgentModelCallLabel(Guid? Subject, string Stage, int Round);

public sealed record AgentModelMessage(AgentModelRole Role, string Content, string? ToolCallId = null, string? ToolName = null, string? ToolArguments = null);

public enum AgentModelRole
{
    User,
    Assistant,
    Tool,
}

public sealed record AgentModelReply(AgentModelReplyKind Kind, string? Text, string? ToolName, string? ToolCallId, JsonElement? Arguments, int PromptTokens, int CompletionTokens, bool ProviderConfigured)
{
    /// <summary>The part of <see cref="PromptTokens"/> the provider had already read, when it says so.</summary>
    public int CachedTokens { get; init; }

    public int Calls { get; init; } = 1;
}

public enum AgentModelReplyKind
{
    Text,
    ToolCall,
    Structured,
    OutOfCredit,
    Unavailable,
}
