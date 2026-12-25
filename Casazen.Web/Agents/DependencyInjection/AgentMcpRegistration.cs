using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Services.Outside;
using Casazen.Web.Agents.Mcp;
using ModelContextProtocol.Protocol;

namespace Casazen.Web.Agents.DependencyInjection;

/// <summary>The door for the assistants of others: the functions of CasaZen, for who connects them with their own account.</summary>
public static class AgentMcpRegistration
{
    public static IServiceCollection AddAgentMcp(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<AgentMcpOptions>().BindConfiguration(AgentMcpOptions.SectionName);
        services.AddScoped<IAgentOutsideAccess, AgentOutsideAccess>();
        services.AddScoped<AgentOutsideWords>();
        services.AddScoped<AgentOutsideRequests>();
        services.AddScoped<IAgentOutsideTools, AgentOutsideTools>();

        services.AddSingleton<AgentMcpSetup>();
        services.AddScoped<AgentMcpTools>();
        services.AddAgentMcpAuthentication();

        // No session is kept between two calls: every request brings its own token and any instance can answer it.
        services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = "casazen", Title = "CasaZen", Version = "1.0.0" };
                options.ServerInstructions = AgentMcpTools.Instructions;
            })
            .WithHttpTransport()
            .WithListToolsHandler(async (request, ct) => await request.Services!.GetRequiredService<AgentMcpTools>().ListAsync(request.User, ct))
            .WithCallToolHandler(async (request, ct) => await request.Services!.GetRequiredService<AgentMcpTools>().CallAsync(request.User, request.Params, ct));
        return services;
    }
}
