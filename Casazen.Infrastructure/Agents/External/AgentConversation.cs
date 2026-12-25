using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Microsoft.Extensions.AI;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>
/// The saved steps as the messages of a request. Every provider refuses a call without its result right after it, a result without its call, and a conversation that
/// does not end with the user's side. A piece of the history that would break those rules is told in words.
/// </summary>
internal static partial class AgentConversation
{
    private const string NothingToSay = "Proceed.";

    private const string EmptyResult = "(empty)";

    public static List<ChatMessage> From(IReadOnlyList<AgentModelMessage> history, bool toolsOffered)
    {
        var messages = new List<ChatMessage>();
        for (var i = 0; i < history.Count; i++)
        {
            var message = history[i];
            if (message.Role == AgentModelRole.Assistant && message.ToolName is not null)
            {
                var result = i + 1 < history.Count && history[i + 1] is { Role: AgentModelRole.Tool } next && next.ToolCallId == message.ToolCallId ? next : null;
                if (result is not null && toolsOffered && !string.IsNullOrWhiteSpace(message.ToolCallId))
                {
                    var id = SafeId(message.ToolCallId);
                    var call = new FunctionCallContent(id, AgentToolSet.WireName(message.ToolName), ReadObject(message.ToolArguments));
                    messages.Add(new ChatMessage(ChatRole.Assistant, string.IsNullOrWhiteSpace(message.Content) ? [call] : [new TextContent(message.Content), call]));
                    messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(id, string.IsNullOrWhiteSpace(result.Content) ? EmptyResult : result.Content)]));
                    i++;
                    continue;
                }

                messages.Add(new ChatMessage(ChatRole.Assistant, $"{message.Content}\nTool used: {message.ToolName} {message.ToolArguments}".Trim()));
                continue;
            }

            if (message.Role == AgentModelRole.Tool)
                messages.Add(new ChatMessage(ChatRole.User, $"Result of the tool {message.ToolName}: {message.Content}"));
            else if (!string.IsNullOrWhiteSpace(message.Content))
                messages.Add(new ChatMessage(message.Role == AgentModelRole.Assistant ? ChatRole.Assistant : ChatRole.User, message.Content));
        }

        if (messages.Count == 0 || messages[0].Role == ChatRole.Assistant)
            messages.Insert(0, new ChatMessage(ChatRole.User, NothingToSay));
        if (messages[^1].Role == ChatRole.Assistant)
            messages.Add(new ChatMessage(ChatRole.User, NothingToSay));
        return messages;
    }

    private static Dictionary<string, object?> ReadObject(string? json)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(string.IsNullOrWhiteSpace(json) ? "{}" : json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string SafeId(string id)
    {
        var safe = UnsafeIdCharacter().Replace(id, "_");
        return safe.Length <= 64 ? safe : safe[^64..];
    }

    [GeneratedRegex("[^A-Za-z0-9_-]", RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeIdCharacter();
}
