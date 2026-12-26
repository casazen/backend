using System.Resources;
using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Knowledge;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Web.Resources;

namespace Casazen.Web.Agents.DependencyInjection;

/// <summary>What the agents know of CasaZen itself.</summary>
public static class AgentKnowledgeRegistration
{
    public static IServiceCollection AddAgentKnowledge(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAgentTexts(AgentConnectionTexts.Resources);

        services.AddSingleton(new GuestRuleTexts(new ResourceManager(typeof(SharedResources).FullName!, typeof(SharedResources).Assembly)));
        services.AddScoped<IProductKnowledge, ProductKnowledge>();
        services.AddScoped<ProductLocalRules>();
        services.AddAgentTool<HelpSearchTool>();
        return services;
    }
}
