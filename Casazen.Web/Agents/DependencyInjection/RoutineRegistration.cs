using System.Resources;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Routines.Contracts;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Builtins;
using Casazen.Infrastructure.Agents.Services.Routines;
using Casazen.Infrastructure.Agents.Services.Steps;
using Casazen.Web.Agents.Mapping;
using Casazen.Web.Resources;

namespace Casazen.Web.Agents.DependencyInjection;

/// <summary>The routines and the jobs CasaZen does by itself, among the flows and as steps of them.</summary>
public static class RoutineRegistration
{
    public static IServiceCollection AddAgentRoutines(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddScoped<IAgentRoutineFlows, AgentRoutineFlows>();
        services.AddScoped<IRoutineFlowGate, AgentRoutineGate>();
        services.AddScoped<AgentRoutineLinks>();
        services.AddScoped<AgentRoutineRuns>();
        services.AddScoped<AgentBuiltins>();
        services.AddScoped<IAgentBuiltinTexts, AgentBuiltinTexts>();
        services.AddAgentTexts(new ResourceManager(typeof(AgentRoutineResources)));
        services.AddAgentStepExecutor<RoutineStepExecutor>();
        services.AddAgentStepExecutor<BuiltinStepExecutor>();
        return services;
    }
}
