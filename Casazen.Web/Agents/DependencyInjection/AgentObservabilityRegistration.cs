using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Web.Agents.HostedServices;

namespace Casazen.Web.Agents.DependencyInjection;

public static class AgentObservabilityRegistration
{
    public static IServiceCollection AddAgentObservability(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<AgentObservabilityOptions>().BindConfiguration(AgentObservabilityOptions.SectionName);
        services.AddScoped<IAgentCallLog, AgentCallLog>();
        services.AddScoped<AgentHealthQueries>();
        services.AddScoped<AgentServiceHealthReader>();
        services.AddScoped<IAgentHealthService, AgentHealthService>();
        services.AddScoped<AgentWriteAudit>();
        services.AddScoped<AgentAlerts>();
        services.AddScoped<AgentMonitorJob>();

        services.AddOptions<AgentEvaluationOptions>().BindConfiguration(AgentEvaluationOptions.SectionName);
        // It holds the collection itself, so it knows also what is registered after this line.
        services.AddSingleton(new AgentEvaluationBlueprint(services));
        services.AddScoped<AgentEvaluationPermission>();
        services.AddScoped<EvaluationSchema>();
        services.AddScoped<AgentEvaluationJanitor>();
        services.AddScoped<AgentEvaluationRound>();
        services.AddScoped<IAgentEvaluationService, AgentEvaluationService>();
        services.AddScoped<AgentEvaluationJob>();
        services.AddHostedService<AgentEvaluationStartHostedService>();
        return services;
    }
}
