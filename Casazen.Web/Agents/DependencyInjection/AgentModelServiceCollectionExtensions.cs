using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Agents.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Casazen.Web.Agents.DependencyInjection;

public static class AgentModelServiceCollectionExtensions
{
    public static IServiceCollection AddAgentModel(this IServiceCollection services)
    {
        services.AddScoped<IAgentNameDirectory, AgentNameDirectory>();
        services.AddScoped<IAgentProviderConnector, AgentProviderConnector>();
        services.AddScoped<IAgentModel, AgentModel>();
        services.AddScoped<IUntrustedReader, UntrustedReader>();
        services.TryAddScoped<IAgentTokenLedger, LoggedAgentTokenLedger>();
        return services;
    }
}
