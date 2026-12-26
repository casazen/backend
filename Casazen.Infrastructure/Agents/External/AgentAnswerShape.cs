using System.Text.RegularExpressions;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>
/// How an answer nobody could read was written, without what it said: the punctuation and the few words of the forms stay, any other word is a dot. It tells a call written by hand
/// from a JSON that was never closed, and can be in a log.
/// </summary>
internal static partial class AgentAnswerShape
{
    private const int Longest = 160;

    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "tool_call", "tool_calls", "function", "functions", "parameter", "parameters", "name", "arguments", "json", "think", "status", "need", "done", "ask", "text", "cannot", "open_page",
        "question", "page", "tool", "response", "answer", "true", "false", "null",
    };

    public static string Of(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var shape = Word().Replace(text, match => Known.Contains(match.Value) ? match.Value : "·");
        shape = Repeated().Replace(Spaces().Replace(shape, " "), "·");
        return shape.Length <= Longest ? shape : $"{shape[..(Longest / 2)]}…{shape[^(Longest / 2)..]}";
    }

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}_@]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex(@"·(?:[\s.,;:'’\-]*·)+", RegexOptions.CultureInvariant)]
    private static partial Regex Repeated();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();
}
