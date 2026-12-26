using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Casazen.Infrastructure.Agents.Services;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>
/// A call some models write in the text, in the form they were trained with, when their provider does not turn it into a call. It is only read here: the tool still has to be one of those
/// offered and its arguments valid, as for any other call.
/// </summary>
internal static partial class AgentWrittenCall
{
    /// <summary>Only when the whole answer is a call: one that is quoted in a sentence can come from what the model was reading.</summary>
    public static AgentAnswerCall? In(string text, AgentToolSet tools)
    {
        if (Tagged().Match(text) is { Success: true } tagged)
        {
            // Without its last tag a call is whole only when each of its values is: half a value would be left out in silence.
            if (!tagged.Groups["end"].Success && !string.IsNullOrWhiteSpace(Parameter().Replace(tagged.Groups["body"].Value, string.Empty)))
                return null;

            var name = tagged.Groups["name"].Value;
            var arguments = new JsonObject();
            foreach (Match parameter in Parameter().Matches(tagged.Groups["body"].Value))
                arguments[parameter.Groups["name"].Value] = ValueOf(parameter.Groups["value"].Value, tools.Find(name), parameter.Groups["name"].Value);
            return new AgentAnswerCall(null, name, arguments.ToJsonString());
        }

        if (Json().Match(text) is not { Success: true } json || !StrictJson.TryRead(json.Groups["json"].Value, out var call) || call.Value.ValueKind != JsonValueKind.Object
            || !call.Value.TryGetProperty("name", out var called) || called.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return new AgentAnswerCall(null, called.GetString(), call.Value.TryGetProperty("arguments", out var given) ? given.GetRawText() : "{}");
    }

    // In this form nothing says whether 7 is a number or a text: the schema of the tool does.
    private static JsonNode? ValueOf(string written, AgentToolSet.Tool? tool, string name)
    {
        var value = written.Trim();
        var isText = tool is not null && tool.Schema.Root.TryGetProperty("properties", out var properties) && properties.TryGetProperty(name, out var property)
                     && property.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "string";
        return !isText && StrictJson.TryRead(value, out var json) ? JsonNode.Parse(json.Value.GetRawText()) : JsonValue.Create(value);
    }

    [GeneratedRegex(@"\A\s*(?:<tool_call>\s*)?<function=(?<name>[A-Za-z0-9_.-]{1,100})>(?<body>(?:(?!</?function|</?tool_call).)*)(?<end></function>)?\s*(?:</tool_call>)?\s*\z", RegexOptions.Singleline | RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex Tagged();

    [GeneratedRegex(@"<parameter=(?<name>[A-Za-z0-9_-]{1,100})>(?<value>.*?)</parameter>", RegexOptions.Singleline | RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex Parameter();

    [GeneratedRegex(@"\A\s*<tool_call>\s*(?<json>\{.*\})\s*(?:</tool_call>)?\s*\z", RegexOptions.Singleline | RegexOptions.CultureInvariant, 1_000)]
    private static partial Regex Json();
}
