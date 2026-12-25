using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Services.Scripts;

namespace Casazen.Web.Agents.DependencyInjection;

public static class AgentScriptServiceCollectionExtensions
{
    public static IServiceCollection AddAgentScripts(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<AgentScriptOptions>()
            .BindConfiguration(AgentScriptOptions.SectionName)
            .ValidateDataAnnotations()
            .Validate(options => TimeZoneInfo.TryFindSystemTimeZoneById(options.TimeZone, out _), "AgentScripts:TimeZone must be an IANA time zone.")
            .ValidateOnStart();

        // One runner for the whole application: it counts the processes that run together.
        services.AddSingleton<IScriptHostLauncher, ScriptHostLauncher>();
        services.AddSingleton<IAgentScriptRunner, IsolatedScriptRunner>();
        services.AddSingleton<IAgentScriptAnalyzer, AgentScriptAnalyzer>();
        services.AddSingleton<IAgentScriptService, AgentScriptService>();
        return services;
    }
}
