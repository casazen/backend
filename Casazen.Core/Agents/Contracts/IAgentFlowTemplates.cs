using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>A flow ready to use, tried on the cases of its tests. <paramref name="Flags"/>: the functions of CasaZen it needs switched on.</summary>
public sealed record AgentFlowTemplate(string Key, AgentFlowText Name, AgentFlowText Description, IReadOnlyList<string> Flags);

public interface IAgentFlowTemplates
{
    IReadOnlyList<AgentFlowTemplate> All { get; }

    /// <summary>The flow with its words in the language of the workspace (<c>it</c> or <c>en</c>). <paramref name="maxAmount"/> is what it may spend for one case without asking.</summary>
    AgentFlowDefinition? DefinitionOf(string key, string language, decimal? maxAmount);

    /// <summary>The scripts of its steps, to be saved with the flow.</summary>
    IReadOnlyList<AgentScriptDraft> ScriptsOf(string key, string language) => [];
}

/// <summary>A ready flow of another part of CasaZen: registered next to the others, it is offered with them.</summary>
public interface IAgentFlowTemplateSource
{
    AgentFlowTemplate Template { get; }

    AgentFlowDefinition DefinitionOf(string language, decimal? maxAmount);

    IReadOnlyList<AgentScriptDraft> ScriptsOf(string language);
}
