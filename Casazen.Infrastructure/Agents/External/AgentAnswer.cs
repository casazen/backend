using System.Text.Json;
using Anthropic.Models.Messages;
using Casazen.Core.Services;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using ChatFinishReason = Microsoft.Extensions.AI.ChatFinishReason;

namespace Casazen.Infrastructure.Agents.External;

internal sealed record AgentAnswer(string Text, IReadOnlyList<AgentAnswerCall> ToolCalls, bool Refused, bool CutShort, long PromptTokens, long CompletionTokens, long CachedTokens)
{
    /// <summary>«Per quale casa? Dimmelo e procedo.»: what comes first is what it wants. A question after a statement only closes the answer.</summary>
    public static bool AsksFirst(string text) => QuestionAtTheStart(text) is not null;

    /// <returns>The question the text begins with, up to its mark. The mark inside an address, «/app/bookings?status=confirmed», ends nothing.</returns>
    public static string? QuestionAtTheStart(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        for (var asks = text.IndexOf('?', StringComparison.Ordinal); asks >= 0; asks = text.IndexOf('?', asks + 1))
        {
            if (asks + 1 == text.Length || char.IsWhiteSpace(text[asks + 1]) || text[asks + 1] is '"' or '»' or ')' or '?' or '!')
                return text.AsSpan(0, asks).IndexOfAny(".!:\n") < 0 ? text[..(asks + 1)] : null;
        }

        return null;
    }

    public static AgentAnswer From(AgentResponse response)
    {
        var contents = response.Messages.SelectMany(message => message.Contents).ToList();
        return new AgentAnswer(
            AiAnswerText.WithoutReasoning(response.Text).Trim(),
            [.. contents.OfType<FunctionCallContent>().Select(call => new AgentAnswerCall(call.CallId, call.Name, Arguments(call)))],
            Refused: response.FinishReason == ChatFinishReason.ContentFilter || contents.OfType<ErrorContent>().Any(error => !string.IsNullOrWhiteSpace(error.Message)),
            CutShort: response.FinishReason == ChatFinishReason.Length,
            response.Usage?.InputTokenCount ?? 0,
            response.Usage?.OutputTokenCount ?? 0,
            response.Usage?.CachedInputTokenCount ?? 0);
    }

    // The text the model wrote, and not the members the library read from it: it drops a text that is not JSON and keeps the last of two members with the same name,
    // so the strict reading of the engine would never see them.
    private static string Arguments(FunctionCallContent call) => call.RawRepresentation switch
    {
        ChatToolCall written => written.FunctionArguments.ToString(),
        ToolUseBlock written when written.RawData.TryGetValue("input", out var input) => input.GetRawText(),
        _ => JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions),
    };
}

internal sealed record AgentAnswerCall(string? Id, string? Name, string Arguments);
