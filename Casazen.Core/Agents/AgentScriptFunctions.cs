using System.Text.RegularExpressions;

namespace Casazen.Core.Agents;

// How the functions of the catalogue are called in a script: cleaning.find_window is casazen.cleaning.findWindow(input).
public static partial class AgentScriptFunctions
{
    public const string RootObject = "casazen";

    public static string ToJavaScript(string tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return WordStart().Replace(tool, match => match.Groups[1].Value.ToUpperInvariant());
    }

    /// <summary>The declared functions by their JavaScript name, or null when two of them would collide in the script or a name is not a catalogue one.</summary>
    public static IReadOnlyDictionary<string, string>? ByJavaScriptName(IReadOnlyList<string> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var names = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var tool in tools.Distinct(StringComparer.Ordinal))
        {
            if (tool is null || !ToolName().IsMatch(tool) || !names.TryAdd(ToJavaScript(tool), tool))
                return null;
        }

        // A name cannot be both a function and the group of other functions.
        return names.Keys.Any(name => names.Keys.Any(other => other.StartsWith(name + ".", StringComparison.Ordinal))) ? null : names;
    }

    [GeneratedRegex(@"^[a-z][a-z0-9]*(_[a-z0-9]+)*(\.[a-z][a-z0-9]*(_[a-z0-9]+)*)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex ToolName();

    [GeneratedRegex("_([a-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex WordStart();
}
