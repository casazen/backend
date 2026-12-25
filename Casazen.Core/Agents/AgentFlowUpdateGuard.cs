using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents;

/// <summary>
/// What an update may change by itself: the functions that took the place of others, and the code that calls them. Goal, starts, order, conditions, confirmations, limits, amounts,
/// addresses and everything else belong to the person.
/// </summary>
public static class AgentFlowUpdateGuard
{
    /// <param name="replacements">The functions that got another name in the release, by the name they had.</param>
    /// <returns>What only the person may accept; empty when nothing of theirs moved.</returns>
    public static IReadOnlyList<string> Differences(AgentFlowContent before, AgentFlowContent after, IReadOnlyDictionary<string, string> replacements)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(replacements);

        var found = new List<string>();
        if (!string.Equals(InOrder(Replaced(before.Definition, replacements)).ToJson(), InOrder(after.Definition).ToJson(), StringComparison.Ordinal))
            found.Add("definition");

        var known = before.Scripts.ToDictionary(script => script.StepKey, StringComparer.Ordinal);
        if (!known.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(after.Scripts.Select(script => script.StepKey)) || known.Count != after.Scripts.Count)
        {
            found.Add("scripts");
            return found;
        }

        foreach (var script in after.Scripts)
        {
            var old = known[script.StepKey];
            if (!script.AllowedFunctions.ToHashSet(StringComparer.Ordinal).IsSubsetOf(old.AllowedFunctions.Select(Renamed)))
                found.Add($"scripts.{script.StepKey}.functions");
            if (!string.Equals(script.Explanation, old.Explanation, StringComparison.Ordinal))
                found.Add($"scripts.{script.StepKey}.explanation");
        }

        return found;

        string Renamed(string function) => replacements.GetValueOrDefault(function, function);
    }

    public static AgentFlowDefinition Replaced(AgentFlowDefinition definition, IReadOnlyDictionary<string, string> replacements)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(replacements);

        return definition with
        {
            Ask = Renamed(definition.Ask),
            Steps = [.. definition.Steps.Select(step => step with { Tools = Renamed(step.Tools) })],
        };

        IReadOnlyList<string> Renamed(IReadOnlyList<string> functions) => [.. functions.Select(function => replacements.GetValueOrDefault(function, function)).Distinct(StringComparer.Ordinal)];
    }

    private static AgentFlowDefinition InOrder(AgentFlowDefinition definition) => definition with
    {
        Ask = [.. definition.Ask.Order(StringComparer.Ordinal)],
        Steps = [.. definition.Steps.Select(step => step with { Tools = [.. step.Tools.Order(StringComparer.Ordinal)] })],
    };
}
