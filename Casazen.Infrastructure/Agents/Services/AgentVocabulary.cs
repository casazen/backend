using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Routines.Services;
using Casazen.Infrastructure.Events;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>What a definition may name today, from the catalogs of the application and the flags that are on.</summary>
public sealed class AgentVocabulary(IAgentToolCatalog tools, IAgentGoalCheckCatalog checks, IAgentSkillCatalog skills, IFeatureFlags featureFlags)
{
    public AgentFlowVocabulary Current()
    {
        var events = Enum.GetValues<RoutineEventType>().Where(type => RoutineEventCatalog.IsAvailable(type, featureFlags)).ToList();
        return new AgentFlowVocabulary(
            [.. tools.All.Where(tool => tool.FeatureFlag is null || featureFlags.IsOn(tool.FeatureFlag)).Select(tool => tool.Name)],
            checks.Codes,
            skills.Names,
            [.. events.Select(NameOf)],
            [.. events.Where(TimeTrigger.StayKinds.ContainsKey).Select(NameOf)]);
    }

    public static string NameOf(RoutineEventType type) => JsonNamingPolicy.CamelCase.ConvertName(type.ToString());
}
