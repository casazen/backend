using Casazen.Core.Features;

namespace Casazen.Core.Agents;

// Every flag of the engine is worth something only while the engine itself is on: turning AgentEngine off closes them all at once.
public static class AgentFeatures
{
    public static bool IsAgentFlag(string flag) => flag is FeatureFlags.AgentEngine or FeatureFlags.AgentBuilder or FeatureFlags.AgentScripts
        or FeatureFlags.AgentWebhooks or FeatureFlags.AgentFlowUpdates or FeatureFlags.AgentMemory or FeatureFlags.AgentImprovement or FeatureFlags.AgentBuilderSkill or FeatureFlags.AgentDistillation
        or FeatureFlags.AutomationSuggestions or FeatureFlags.AgentMcp or FeatureFlags.AgentBrowser or FeatureFlags.AgentSpidAccess;

    public static bool IsOn(this IFeatureFlags featureFlags, string flag)
    {
        ArgumentNullException.ThrowIfNull(featureFlags);
        return (!IsAgentFlag(flag) || featureFlags.IsEnabled(FeatureFlags.AgentEngine)) && featureFlags.IsEnabled(flag);
    }
}
