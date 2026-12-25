using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Tests.Integration.Agents;

/// <summary>
/// A ready flow after a person has added a sentence of their own to the tasks. The rules of CasaZen no longer say the whole work, so the AI decides: it is how the cases about what an AI gets
/// wrong reach one.
/// </summary>
internal static class OwnWords
{
    /// <summary>A case that does not say how the flow is written has to end the same way with the rules and with the AI.</summary>
    public static IReadOnlyList<bool> WaysOf(bool? inOwnWords) => inOwnWords is { } only ? [only] : [false, true];

    public static AgentFlowDefinition In(AgentFlowDefinition definition) => definition with
    {
        Steps = [.. definition.Steps.Select(step => step.Kind == AgentStepKind.Agent ? step with { Message = $"{step.Message} Usa sempre un tono gentile." } : step)],
    };
}
