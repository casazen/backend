using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Web.Agents.Mapping;

namespace Casazen.Web.Agents.DependencyInjection;

/// <summary>The Builder. A step that needs a target adds an <see cref="IAgentStepTargets"/>: from then on the Builder knows it too.</summary>
public static class AgentBuilderRegistration
{
    public static IServiceCollection AddAgentBuilder(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<AgentBuilderOptions>().BindConfiguration(AgentBuilderOptions.SectionName);

        services.AddScoped<BuilderCatalog>();
        services.AddScoped<BuilderDirectory>();
        services.AddScoped<BuilderExperience>();
        services.AddScoped<BuilderSignals>();
        services.AddScoped<IAgentBuilderMemory, BuilderMemory>();
        services.AddScoped<BuilderModel>();
        services.AddScoped<BuilderNeeds>();
        services.AddScoped<BuilderActions>();
        services.AddScoped<BuilderFiles>();
        services.AddScoped<BuilderRoutines>();
        services.AddScoped<BuilderConversation>();
        services.AddScoped<BuilderLaunch>();
        services.AddScoped<BuilderOwners>();
        services.AddScoped<BuilderDraftCleaner>();
        services.AddScoped<AgentFlowComposer>();
        services.AddScoped<IAgentFlowComposer>(provider => provider.GetRequiredService<AgentFlowComposer>());
        services.AddScoped<IAgentRequestService, AgentRequestService>();
        services.AddScoped<IAgentReadyFlows, AgentReadyFlows>();
        services.AddScoped<IAgentStepTargets, WebhookStepTargets>();
        services.AddScoped<AgentRequestMapper>();
        services.AddScoped<IAgentRequestScreen, AgentRequestScreen>();
        return services;
    }
}
