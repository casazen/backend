using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Memory;

public sealed class AgentMemberDataEraser(AppDbContext db) : IAgentMemberDataEraser
{
    public async Task<int> EraseAsync(Guid orgId, Guid memberId, string userId, CancellationToken ct)
    {
        var actions = await db.OperatorActions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(a => a.OrgId == orgId && a.UserId == userId).ToListAsync(ct);
        var suggestions = await db.AutomationSuggestions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(s => s.OrgId == orgId && s.UserId == userId).ToListAsync(ct);
        var memories = await db.AgentMemories.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(m => m.OrgId == orgId && ((m.SubjectType == AgentMemorySubjectTypes.Member && m.SubjectId == memberId) || m.CreatedByUserId == userId || m.DecidedByUserId == userId))
            .ToListAsync(ct);
        var about = memories.Where(m => m.SubjectType == AgentMemorySubjectTypes.Member && m.SubjectId == memberId).ToList();
        db.OperatorActions.RemoveRange(actions);
        db.AutomationSuggestions.RemoveRange(suggestions);
        db.AgentMemories.RemoveRange(about);

        // What they wrote about a house or a supplier still holds for the organization: only who wrote it goes away.
        foreach (var memory in memories.Except(about))
        {
            if (memory.CreatedByUserId == userId)
                memory.CreatedByUserId = null;
            if (memory.DecidedByUserId == userId)
                memory.DecidedByUserId = null;
        }

        foreach (var experience in await db.AgentBuilderExperiences.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(e => e.OrgId == orgId && e.UserId == userId).ToListAsync(ct))
            experience.UserId = null;
        foreach (var signal in await db.AgentBuilderSignals.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(s => s.OrgId == orgId && s.UserId == userId).ToListAsync(ct))
            signal.UserId = null;

        return actions.Count + suggestions.Count + about.Count;
    }
}
