using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Services;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentSpecialists : IAgentSpecialists
{
    public IReadOnlyList<AgentSpecialistCard> All { get; } = AgentSpecialistCatalog.All.Select(CardOf).ToList();

    public AgentSpecialistCard? Find(string key) => All.FirstOrDefault(card => string.Equals(card.Key, key, StringComparison.Ordinal));

    private static AgentSpecialistCard CardOf(AgentSpecialist specialist)
    {
        var name = $"AgentSpecialist{AgentTextKeys.Pascal(specialist.Key)}";
        return new AgentSpecialistCard(
            specialist.Key, AgentCatalogTexts.Of(name), AgentCatalogTexts.Of($"{name}Mission"), AgentCatalogTexts.Of($"{name}NeverAlone"), specialist.UsesAi, specialist.Skills, specialist.Tools);
    }
}
