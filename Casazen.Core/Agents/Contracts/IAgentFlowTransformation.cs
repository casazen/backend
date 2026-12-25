using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// How a flow written for one version of a function goes on with the next one. It ships with the release that changes the function and gives every customer the same result, with no AI
/// credit. It has no effect of its own: what comes out is checked and tried like any other version.
/// </summary>
public interface IAgentFlowTransformation
{
    string Function { get; }

    int FromVersion { get; }

    /// <summary>The function that takes its place: the same one, unless the release gave it another name.</summary>
    string Replacement => Function;

    int ToVersion { get; }

    AgentFlowContent Apply(AgentFlowContent content);
}

/// <summary>What a version of a flow is made of: its definition and the code of its scripts.</summary>
public sealed record AgentFlowContent(AgentFlowDefinition Definition, IReadOnlyList<AgentScriptDraft> Scripts);
