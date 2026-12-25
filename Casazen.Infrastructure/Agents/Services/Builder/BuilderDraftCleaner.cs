using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>Takes away the routines made for a trial nobody went on with. They are switched off, but they would stay in the list of the organization without anybody knowing why.</summary>
public sealed class BuilderDraftCleaner(AppDbContext db, IServiceScopeFactory scopes, ILogger<BuilderDraftCleaner> logger)
{
    /// <summary>To be called before the expired requests are deleted: afterwards nobody knows which routines were theirs.</summary>
    public async Task DiscardExpiredAsync(DateTime now, CancellationToken ct)
    {
        var expired = db.AgentRequests.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(request => request.ExpiresAt < now && request.Status != AgentRequestStatus.Done && request.Status != AgentRequestStatus.NotPossible)
            .Select(request => new { request.Id, request.OrgId, request.UserId, request.StateJson })
            .AsAsyncEnumerable();
        await foreach (var request in expired.WithCancellation(ct))
        {
            if (AgentRequestState.FromStored(request.StateJson).Proposal is not { } proposal || proposal.Routines.All(routine => routine.RoutineId is null))
                continue;

            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(request.OrgId);
            if (await scope.ServiceProvider.GetRequiredService<IAgentReachReader>().ReachAsync(request.OrgId, request.UserId, ct) is not { } reach)
                continue;

            await scope.ServiceProvider.GetRequiredService<BuilderRoutines>().DiscardAsync(request.OrgId, reach, proposal, ct);
            logger.LogInformation("The routines tried by the expired request {RequestId} of org {OrgId} were taken away", request.Id, request.OrgId);
        }
    }
}
