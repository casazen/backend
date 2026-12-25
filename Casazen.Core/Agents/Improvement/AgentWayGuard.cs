using System.Text.Json;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Improvement;

/// <summary>A way changes who does the work, never the work: the flow stays the same to the letter, and every action is one the step may already do.</summary>
public static class AgentWayGuard
{
    private const int LongestWay = 24_000;

    public static IReadOnlyList<string> Problems(AgentFlowDefinition before, AgentFlowDefinition after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        if (Without(before) != Without(after))
            return ["definition"];

        var changed = after.Steps.Where((step, i) => AgentJson.Serialize(step) != AgentJson.Serialize(before.Steps[i])).ToList();
        return changed.Count > 0 && changed.All(step => step is { Kind: AgentStepKind.Agent, Way: { } way } && IsWithin(way, step.Tools)) ? [] : ["way"];
    }

    public static bool IsWithin(AgentStepWay way, IReadOnlyList<string> tools)
    {
        ArgumentNullException.ThrowIfNull(way);
        ArgumentNullException.ThrowIfNull(tools);

        return way.Moves.Count is > 0 and <= AgentStepWay.MostMoves
               && way.Moves.All(move => tools.Contains(move.Tool, StringComparer.Ordinal) && move.Input.ValueKind == JsonValueKind.Object)
               && (way.Ends || way.Moves.All(move => move.Reads))
               && AgentJson.Serialize(way).Length <= LongestWay;
    }

    private static string Without(AgentFlowDefinition definition) => (definition with { Steps = [.. definition.Steps.Select(step => step with { Way = null })] }).ToJson();
}
