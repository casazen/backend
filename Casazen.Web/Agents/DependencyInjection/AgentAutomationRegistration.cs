using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Steps;
using Casazen.Infrastructure.Agents.Services.Updates;
using Casazen.Web.Agents.Hubs;
using Casazen.Web.Agents.Support;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Casazen.Web.Agents.DependencyInjection;

/// <summary>The steps that run code or speak with other services, the calls that start a flow from outside, and the updates of the flows after a release.</summary>
public static class AgentAutomationRegistration
{
    public static IServiceCollection AddAgentAutomation(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAgentTexts(AgentAutomationTexts.Resources);
        services.AddAgentStepExecutor<ScriptStepExecutor>();

        services.AddScoped<IAgentWebhookTargets, AgentWebhookTargets>();
        services.AddScoped<AgentWebhookPayload>();
        services.AddSingleton<IAgentWebhookSender, AgentWebhookSender>();
        services.AddAgentStepExecutor<WebhookStepExecutor>();

        services.AddScoped<IAgentWebhookKeys, AgentWebhookKeys>();
        services.AddScoped<IAgentWebhookInbox, AgentWebhookInbox>();
        services.AddSingleton<AgentWebhookIpRateLimiter>();

        services.TryAddScoped<IAgentToolReleases, AgentToolReleases>();
        services.AddSingleton<AgentFlowTransformations>();
        services.AddScoped<AgentUpdateNotices>();
        services.AddScoped<IAgentFlowAdapter, AgentFlowAdapter>();
        services.AddScoped<IAgentFlowUpdater, AgentFlowUpdater>();
        services.AddScoped<IAgentNotices, AgentNotices>();
        services.AddSingleton<IAgentNoticePublisher, SignalRAgentNoticePublisher>();
        services.AddScoped<AgentFlowUpdateJob>();
        return services;
    }
}
