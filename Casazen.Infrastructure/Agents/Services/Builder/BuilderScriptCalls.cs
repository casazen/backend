using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>What the code of a script calls, read without running it.</summary>
internal static partial class BuilderScriptCalls
{
    public static List<string> Of(string code, BuilderAbilities abilities)
    {
        var called = Call().Matches(code).Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        return [.. abilities.Tools.Concat(abilities.Blocked.Select(blocked => blocked.Tool)).Select(tool => tool.Name).Where(name => called.Contains(AgentScriptFunctions.ToJavaScript(name))).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Every call of the function passes an object written there, with names the function takes and none of the needed ones missing. <c>false</c> also when it cannot be told: then
    /// whoever wrote it has to look at it again.
    /// </summary>
    public static bool PassesWhatIsTaken(string code, AgentToolDescriptor tool)
    {
        using var schema = JsonDocument.Parse(tool.InputSchema);
        var known = schema.RootElement.TryGetProperty("properties", out var properties) ? properties.EnumerateObject().Select(member => member.Name).ToHashSet(StringComparer.Ordinal) : [];
        var needed = schema.RootElement.TryGetProperty("required", out var required) ? required.EnumerateArray().Select(name => name.GetString()!).ToList() : [];
        var function = AgentScriptFunctions.ToJavaScript(tool.Name);
        return Call().Matches(code).Where(match => match.Groups[1].Value == function)
            .All(match => NamesIn(code, match.Index + match.Length) is { } passed && passed.All(known.Contains) && needed.TrueForAll(passed.Contains));
    }

    private static List<string>? NamesIn(string code, int from)
    {
        var at = SkipSpaces(code, from);
        if (at < code.Length && code[at] == ')')
            return [];
        if (at >= code.Length || code[at] != '{')
            return null;

        var names = new List<string>();
        var depth = 0;
        var isName = false;
        for (; at < code.Length; at++)
        {
            var letter = code[at];
            if (letter is '"' or '\'' or '`')
            {
                if (isName)
                    return null;
                at = code.IndexOf(letter, at + 1);
                if (at < 0)
                    return null;
            }
            else if (letter is '{' or '[' or '(')
            {
                depth++;
                isName = depth == 1;
            }
            else if (letter is '}' or ']' or ')')
            {
                if (--depth == 0)
                    return names;
            }
            else if (letter == ',' && depth == 1)
            {
                isName = true;
            }
            else if (isName && !char.IsWhiteSpace(letter))
            {
                if (Name().Match(code, at) is not { Success: true } name)
                    return null;
                names.Add(name.Value);
                at += name.Length - 1;
                isName = false;
            }
        }

        return null;
    }

    private static int SkipSpaces(string code, int at)
    {
        while (at < code.Length && char.IsWhiteSpace(code[at]))
            at++;
        return at;
    }

    [GeneratedRegex($@"\b{AgentScriptFunctions.RootObject}\.([A-Za-z0-9]+(?:\.[A-Za-z0-9]+)+)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex Call();

    [GeneratedRegex(@"\G[A-Za-z_$][\w$]*", RegexOptions.CultureInvariant)]
    private static partial Regex Name();
}
