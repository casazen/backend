using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Improvement;
using Casazen.Web.Agents.Mapping;

namespace Casazen.Web.Agents.DependencyInjection;

/// <summary>The lessons of the finished cases, the better versions tried on them and the observation after a yes.</summary>
public static class AgentImprovementRegistration
{
    public static IServiceCollection AddAgentImprovement(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<AgentImprovementOptions>().BindConfiguration(AgentImprovementOptions.SectionName);
        services.AddAgentTexts(AgentImprovementTexts.Resources);

        services.AddScoped<AgentToolRunner>();
        services.AddScoped<IAgentToolRunner, ObservedAgentToolRunner>();

        services.AddScoped<AgentFlowsInUse>();
        services.AddScoped<AgentCaseReader>();
        services.AddScoped<AgentLessonBook>();
        services.AddScoped<AgentCaseBook>();
        services.AddScoped<AgentCandidateWriter>();
        services.AddScoped<AgentImprovementTrials>();
        services.AddScoped<AgentWayFinder>();
        services.AddScoped<AgentLighterWork>();
        services.AddScoped<AgentImprover>();
        services.AddScoped<AgentSolvedErrors>();
        services.AddScoped<AgentImprovementObserver>();
        services.AddScoped<IAgentImprovements, AgentImprovementService>();
        services.AddScoped<AgentImprovementDtoMapper>();
        services.AddScoped<AgentImprovementJob>();
        return services;
    }
}
