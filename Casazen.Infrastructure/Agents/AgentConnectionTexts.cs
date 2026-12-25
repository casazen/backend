using System.Resources;

namespace Casazen.Infrastructure.Agents;

/// <summary>The words of what the agents know of CasaZen and of the assistants connected from outside, with the same keys in Italian and in English.</summary>
public static class AgentConnectionTexts
{
    public const string ResourceName = "Casazen.Infrastructure.Agents.AgentConnectionTexts";

    public static ResourceManager Resources { get; } = new(ResourceName, typeof(AgentConnectionTexts).Assembly);
}
