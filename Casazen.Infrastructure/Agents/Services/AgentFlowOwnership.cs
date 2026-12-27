using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentFlowOwnership(AppDbContext db, AgentBell bell, IAgentReachReader reaches, TimeProvider clock, ILogger<AgentFlowOwnership> logger) : IAgentFlowOwnership
{
    public async Task<int> HandOverFlowsAsync(Guid orgId, string userId, CancellationToken ct)
    {
        var flows = await db.AgentFlows
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(flow => flow.OrgId == orgId && flow.OwnerUserId == userId && flow.DeletedAt == null)
            .ToListAsync(ct);
        if (flows.Count == 0)
            return 0;

        var next = await AdministratorAsync(orgId, userId, ct);
        var houses = await HousesOfAsync(orgId, userId, ct);
        foreach (var flow in flows)
            await MoveAsync(flow, next, AgentOwnerLoss.Left, houses, ct);
        return flows.Count;
    }

    public async Task<string?> HandOverFlowAsync(AgentFlow flow, AgentOwnerLoss why, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(flow);
        var next = await AdministratorAsync(flow.OrgId, flow.OwnerUserId, ct);
        if (next is not null || why == AgentOwnerLoss.Left)
            await MoveAsync(flow, next, why, await HousesOfAsync(flow.OrgId, flow.OwnerUserId, ct), ct);
        return next;
    }

    // Null for who reaches every house, and for who is already out of the team: nobody knows any more where they worked.
    private async Task<IReadOnlySet<Guid>?> HousesOfAsync(Guid orgId, string userId, CancellationToken ct) =>
        (await reaches.ReachAsync(orgId, userId, ct))?.PropertyIds;

    // An administrator before the owner of the organization, the longest in the team first: the same choice whoever asks.
    public Task<string?> AdministratorAsync(Guid orgId, string exceptUserId, CancellationToken ct) =>
        db.OrgMembers
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(member => member.OrgId == orgId && member.UserId != exceptUserId && member.Status == OrgMemberStatus.Active && (member.Role == OrgRole.Admin || member.Role == OrgRole.Owner))
            .Where(member => db.Users.Any(user => user.Id == member.UserId && user.OrgId == orgId && user.IsActive))
            .OrderBy(member => member.Role == OrgRole.Admin ? 0 : 1)
            .ThenBy(member => member.CreatedAt)
            .ThenBy(member => member.UserId)
            .Select(member => member.UserId)
            .FirstOrDefaultAsync(ct);

    private async Task MoveAsync(AgentFlow flow, string? next, AgentOwnerLoss why, IReadOnlySet<Guid>? houses, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        flow.UpdatedAt = now;
        if (next is null)
        {
            logger.LogWarning("Agent flow {FlowId} of org {OrgId} has lost its owner and there is no administrator to give it to: it stops", flow.Id, flow.OrgId);
            flow.AttentionCode = AgentReasons.OwnerMissing;
            if (flow.Status == AgentFlowStatus.Active)
                flow.Status = AgentFlowStatus.NeedsAttention;
            return;
        }

        logger.LogInformation("Agent flow {FlowId} of org {OrgId} passes to an administrator: its owner {Why}", flow.Id, flow.OrgId, why);
        var previous = flow.OwnerUserId;
        flow.OwnerUserId = next;
        // A flow without a list works on the houses of its owner, and an administrator reaches them all: it goes on where it worked, not everywhere.
        if (flow.PropertyIds is null && houses is not null)
            flow.PropertyIds = [.. houses.Order()];
        db.AgentFlowNotices.Add(new AgentFlowNotice
        {
            OrgId = flow.OrgId,
            FlowId = flow.Id,
            FromVersion = flow.ActiveVersion,
            ToVersion = flow.ActiveVersion,
            ItemsJson = AgentJson.Serialize<IReadOnlyList<AgentNoticeItem>>(
            [
                new AgentNoticeItem(
                    new AgentFlowText("Ora il flusso è tuo", "The flow is yours now"),
                    why == AgentOwnerLoss.Left
                        ? new AgentFlowText(
                            "Chi lo gestiva non fa più parte dell'organizzazione. Il flusso continua come prima, con i tuoi permessi.",
                            "The person who ran it is no longer in the organization. The flow goes on as before, with your permissions.")
                        : new AgentFlowText(
                            "Chi lo gestiva non ha più i permessi per farlo lavorare. Il flusso continua come prima, con i tuoi permessi.",
                            "The person who ran it no longer has the permissions it needs. The flow goes on as before, with your permissions."))
                {
                    PreviousOwnerId = previous,
                },
            ]),
            UserId = next,
            Status = AgentFlowNoticeStatus.Applied,
            CreatedAt = now,
        });
        await bell.AddOwnerChangedAsync(flow, ct);
    }
}
