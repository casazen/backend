using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Updates;

public sealed class AgentNotices(AppDbContext db, IAgentReachReader reaches, TimeProvider clock) : IAgentNotices
{
    private const int MaxNotices = 50;

    public async Task<IReadOnlyList<AgentNoticeView>> ListAsync(Guid orgId, string userId, CancellationToken ct)
    {
        if (await reaches.ReachAsync(orgId, userId, ct) is not { } reach)
            throw AgentErrors.NoAccess();

        var rows = await db.AgentFlowNotices.AsNoTracking()
            .Where(notice => notice.OrgId == orgId && notice.UserId == userId && notice.SeenAt == null)
            .Join(db.AgentFlows.AsNoTracking().Where(flow => flow.OrgId == orgId && flow.DeletedAt == null), notice => notice.FlowId, flow => flow.Id, (notice, flow) => new { notice, flow })
            // What was still to decide about a version is over when the person has chosen another one.
            .Where(row => row.notice.Status == AgentFlowNoticeStatus.Applied || row.notice.FromVersion == row.flow.ActiveVersion)
            .OrderByDescending(row => row.notice.CreatedAt).ThenBy(row => row.notice.Id)
            .Take(MaxNotices)
            .ToListAsync(ct);
        var seen = rows.Where(row => AgentFlowRules.CanSee(row.flow, userId, reach)).ToList();
        var people = await AgentPeople.NamesAsync(db, seen.Select(row => AgentNoticeItem.PreviousOwnerOf(row.notice)).OfType<string>(), ct);
        return seen.Select(row => new AgentNoticeView(row.flow, row.notice, people)).ToList();
    }

    public async Task SeeAsync(Guid orgId, string userId, Guid noticeId, CancellationToken ct)
    {
        var notice = await db.AgentFlowNotices.FirstOrDefaultAsync(row => row.OrgId == orgId && row.UserId == userId && row.Id == noticeId, ct)
                     ?? throw new NotFoundException("The notice was not found or is of somebody else") { Code = "agent_notice_not_found", MessageKey = "AgentNoticeNotFound" };
        if (notice.SeenAt is not null)
            return;

        notice.SeenAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
    }
}
