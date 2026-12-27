using Casazen.Core.Agents.Options;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Steps;

/// <summary>
/// What the AI may cost a flow in a day. Every run has its own limit, but a flow that starts again and again would add them up until the credit of the organization is over. A flow on
/// trial writes nothing and asks the AI all the same: its runs count like the others.
/// </summary>
public sealed class AgentFlowBudget(AppDbContext db, TimeProvider clock, IOptions<AgentEngineOptions> options, ILogger<AgentFlowBudget> logger)
{
    public async Task<bool> HasRoomAsync(Guid orgId, Guid flowId, CancellationToken ct)
    {
        var most = options.Value.MaxFlowTokensPerDay;
        if (most <= 0)
            return true;

        var today = RomeCalendar.StartOfDayUtc(clock.TodayInRomeAsDateOnly());
        var spent = await db.AgentRuns.AsNoTracking()
            .Where(run => run.OrgId == orgId && run.FlowId == flowId && run.StartedAt >= today)
            .SumAsync(run => (long)run.TokensUsed, ct);
        if (spent < most)
            return true;

        logger.LogWarning("Flow {FlowId} of org {OrgId} used {Tokens} tokens today, and {Limit} is the most it may use", flowId, orgId, spent, most);
        return false;
    }
}
