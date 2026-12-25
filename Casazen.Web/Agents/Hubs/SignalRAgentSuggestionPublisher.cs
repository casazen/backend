using Casazen.Core.Agents.Contracts;
using Casazen.Core.Authorization;
using Casazen.Core.Multitenancy;
using Casazen.Web.Hubs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.SignalR;

namespace Casazen.Web.Agents.Hubs;

/// <summary>Only the person who repeats the action hears of it: what somebody does is not news for the colleagues.</summary>
public sealed class SignalRAgentSuggestionPublisher(IHubContext<NotificationsHub> hub, IServiceScopeFactory scopes, ILogger<SignalRAgentSuggestionPublisher> logger) : IAgentSuggestionPublisher
{
    public async Task SuggestedAsync(Guid orgId, string userId, Guid suggestionId, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
            if (await scope.ServiceProvider.GetRequiredService<IAgentAccess>().CanAsync(orgId, userId, HostPermissions.AgentsRead, null, ct) && await DemoWorkspaces.CanPublishAsync(scopes, userId, ct))
                await hub.Clients.Group(NotificationsHub.GroupFor(userId)).SendAsync(NotificationsHub.AgentSuggestionMethod, new AgentSuggestionMessage(suggestionId), ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The real-time notice of suggestion {SuggestionId} could not be published", suggestionId);
        }
    }
}

public sealed record AgentSuggestionMessage(Guid Id);
