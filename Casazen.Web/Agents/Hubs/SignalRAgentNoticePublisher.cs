using Casazen.Core.Agents.Contracts;
using Casazen.Web.Hubs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.SignalR;

namespace Casazen.Web.Agents.Hubs;

public sealed class SignalRAgentNoticePublisher(IHubContext<NotificationsHub> hub, IServiceScopeFactory scopes, ILogger<SignalRAgentNoticePublisher> logger) : IAgentNoticePublisher
{
    public async Task PublishAsync(string userId, Guid noticeId, CancellationToken ct)
    {
        try
        {
            if (await DemoWorkspaces.CanPublishAsync(scopes, userId, ct))
                await hub.Clients.Group(NotificationsHub.GroupFor(userId)).SendAsync(NotificationsHub.AgentNoticeMethod, new AgentNoticeMessage(noticeId), ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The real-time update of agent notice {NoticeId} could not be published", noticeId);
        }
    }
}

public sealed record AgentNoticeMessage(Guid Id);
