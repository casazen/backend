using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Data;
using Casazen.Web.Agents.Mapping;
using Casazen.Web.Hubs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Agents.Hubs;

/// <summary>Sends what moved to the members who may open the run, and to nobody else. It never throws: a session that misses an event reads the state at its next request.</summary>
public sealed class SignalRAgentRealtimePublisher(IHubContext<NotificationsHub> hub, IServiceScopeFactory scopes, ILogger<SignalRAgentRealtimePublisher> logger) : IAgentRealtimePublisher
{
    public Task RunChangedAsync(Guid orgId, Guid runId, Guid flowId, Guid? propertyId, AgentRunStatus status, CancellationToken ct) =>
        SendAsync(orgId, runId, propertyId, NotificationsHub.AgentRunChangedMethod, _ => new AgentRunChangedMessage(runId, flowId, AgentDtoMapper.NameOf(status)), ct);

    public Task QuestionAsync(Guid orgId, Guid runId, Guid? propertyId, AgentQuestion question, CancellationToken ct) =>
        SendAsync(
            orgId, runId, propertyId, NotificationsHub.AgentQuestionMethod,
            services => new AgentQuestionMessage(runId, services.GetRequiredService<IAgentTextRenderer>().Question(question).Title), ct);

    private async Task SendAsync(Guid orgId, Guid runId, Guid? propertyId, string method, Func<IServiceProvider, object> message, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var access = scope.ServiceProvider.GetRequiredService<IAgentAccess>();
            var reaches = scope.ServiceProvider.GetRequiredService<IAgentReachReader>();
            var userIds = await db.Users.AsNoTracking().Where(user => user.OrgId == orgId && user.IsActive).Select(user => user.Id).ToListAsync(ct);
            var body = message(scope.ServiceProvider);
            foreach (var userId in userIds)
            {
                if (await reaches.ReachAsync(orgId, userId, ct) is { } reach && reach.Reaches(propertyId)
                    && await access.CanAsync(orgId, userId, HostPermissions.AgentsRead, null, ct)
                    && await DemoWorkspaces.CanPublishAsync(scopes, userId, ct))
                    await hub.Clients.Group(NotificationsHub.GroupFor(userId)).SendAsync(method, body, ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The real-time update {Method} of agent run {RunId} could not be published", method, runId);
        }
    }
}

public sealed record AgentRunChangedMessage(Guid RunId, Guid FlowId, string Status);

public sealed record AgentQuestionMessage(Guid RunId, string Title);
