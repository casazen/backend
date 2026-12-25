using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>The flows stopped at the door of a site. One access lets all of them go on.</summary>
public sealed class PortalWaits(IServiceScopeFactory scopes)
{
    /// <summary>The mark of these waits. It is no event of the application: only this class ends them.</summary>
    public const string EventType = "PortalAccess";

    public async Task WakeAsync(Guid orgId, Guid connectionId, CancellationToken ct)
    {
        List<Guid> waiting;
        await using (var scope = EnterOrg(orgId))
        {
            waiting = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentWaits.AsNoTracking()
                .Where(wait => wait.OrgId == orgId && wait.EventType == EventType && wait.EventEntityId == connectionId && wait.ResolvedAt == null)
                .Select(wait => wait.Id)
                .ToListAsync(ct);
        }

        foreach (var wait in waiting)
        {
            await using var scope = EnterOrg(orgId);
            await scope.ServiceProvider.GetRequiredService<IAgentQuestions>().WakeAsync(orgId, wait, AgentAnswerOptions.Event, null, ct);
        }
    }

    /// <summary>Whether another flow already asked a person for this access.</summary>
    public async Task<bool> IsAskedAsync(Guid orgId, Guid connectionId, Guid? exceptRunId, CancellationToken ct)
    {
        await using var scope = EnterOrg(orgId);
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentWaits.AsNoTracking()
            .AnyAsync(
                wait => wait.OrgId == orgId && wait.EventType == EventType && wait.EventEntityId == connectionId && wait.ResolvedAt == null
                        && wait.Kind == AgentWaitKind.PersonalAccess && wait.RunId != exceptRunId,
                ct);
    }

    private AsyncServiceScope EnterOrg(Guid orgId)
    {
        var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        return scope;
    }
}
