using Casazen.Core.Agents;
using Casazen.Core.Agents.Options;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>A round needs an environment that is not production and a configuration that says so: one of the two alone never opens it.</summary>
public sealed class AgentEvaluationPermission(
    IHostEnvironment environment, IConfiguration configuration, IOptionsMonitor<AgentEvaluationOptions> options, IFeatureFlags featureFlags, IAiRuntimeSettings ai)
{
    private const string HostingName = "RAILWAY_ENVIRONMENT_NAME";
    private const string HostingTest = "test";

    // The application and its hosting both say where they are, and one word of production is enough: a wrong setting of either must not open a round there.
    public bool IsProduction =>
        environment.IsProduction() || (configuration[HostingName] is { Length: > 0 } name && !string.Equals(name, HostingTest, StringComparison.OrdinalIgnoreCase));

    /// <summary>Why a round cannot start here, or <c>null</c>.</summary>
    public async Task<string?> DeniedAsync(CancellationToken ct)
    {
        if (IsProduction)
            return AgentEvaluationReasons.Production;
        if (!options.CurrentValue.Enabled)
            return AgentEvaluationReasons.NotEnabled;
        if (!featureFlags.IsEnabled(FeatureFlags.AgentEngine))
            return AgentEvaluationReasons.EngineOff;
        return (await ai.GetEffectiveAsync(ct)).IsExternalProviderActive() ? null : AgentEvaluationReasons.AiNotConfigured;
    }
}
