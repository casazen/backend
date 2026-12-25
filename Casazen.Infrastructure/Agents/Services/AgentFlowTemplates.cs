using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentFlowTemplates(IEnumerable<IAgentFlowTemplateSource>? sources = null) : IAgentFlowTemplates
{
    private readonly IReadOnlyList<IAgentFlowTemplateSource> _sources = sources?.ToList() ?? [];

    public IReadOnlyList<AgentFlowTemplate> All => field ??= [CleaningsBetweenStays.Template, OneMoreNight.Template, HouseGuideByQuestions.Template, .. _sources.Select(source => source.Template)];

    public AgentFlowDefinition? DefinitionOf(string key, string language, decimal? maxAmount) => key switch
    {
        CleaningsBetweenStays.Key => CleaningsBetweenStays.DefinitionOf(language, maxAmount),
        OneMoreNight.Key => OneMoreNight.DefinitionOf(language, maxAmount),
        HouseGuideByQuestions.Key => HouseGuideByQuestions.DefinitionOf(language, maxAmount),
        _ => Find(key)?.DefinitionOf(language, maxAmount),
    };

    public IReadOnlyList<AgentScriptDraft> ScriptsOf(string key, string language) => Find(key)?.ScriptsOf(language) ?? [];

    private IAgentFlowTemplateSource? Find(string key) => _sources.FirstOrDefault(source => string.Equals(source.Template.Key, key, StringComparison.Ordinal));
}
