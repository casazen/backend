using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents.Services.Scripts;

namespace Casazen.Infrastructure.Agents.Services.Updates;

/// <summary>The commonest transformation of a release: a function that only has another name. Steps, confirmations and code follow it.</summary>
public sealed class AgentFunctionRename(string function, int fromVersion, string replacement, int toVersion) : IAgentFlowTransformation
{
    public string Function => function;

    public int FromVersion => fromVersion;

    public string Replacement => replacement;

    public int ToVersion => toVersion;

    public AgentFlowContent Apply(AgentFlowContent content)
    {
        ArgumentNullException.ThrowIfNull(content);

        var names = new Dictionary<string, string>(StringComparer.Ordinal) { [function] = replacement };
        return new AgentFlowContent(AgentFlowUpdateGuard.Replaced(content.Definition, names), [.. content.Scripts.Select(Renamed)]);
    }

    private AgentScriptDraft Renamed(AgentScriptDraft script) =>
        script.AllowedFunctions.Contains(function, StringComparer.Ordinal)
            ? script with
            {
                Code = AgentScriptCalls.Renamed(script.Code, AgentScriptFunctions.ToJavaScript(function), AgentScriptFunctions.ToJavaScript(replacement)),
                AllowedFunctions = [.. script.AllowedFunctions.Select(name => name == function ? replacement : name).Distinct(StringComparer.Ordinal)],
            }
            : script;
}
