using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>What the improvement and the update of the flows may cost an organization in a day. Nobody asked for that work, so it never takes the credit of the work somebody did ask for.</summary>
public sealed class AgentUpkeepBudget(AppDbContext db, TimeProvider clock, IOptions<AgentImprovementOptions> options, ILogger<AgentUpkeepBudget> logger)
{
    public async Task<bool> HasRoomAsync(Guid orgId, CancellationToken ct)
    {
        var most = options.Value.MaxTokensPerDay;
        if (most <= 0)
            return true;

        var today = RomeCalendar.StartOfDayUtc(clock.TodayInRomeAsDateOnly());
        var spent = await db.AgentCalls.AsNoTracking()
            .Where(call => call.OrgId == orgId && call.At >= today && call.Kind == AgentCallKind.Model && call.Tool == AgentTokenPurposes.Updates)
            .SumAsync(call => (long)call.Tokens, ct);
        if (spent < most)
            return true;

        logger.LogInformation("Org {OrgId} used {Tokens} tokens today for the improvement and the update of its flows, and {Limit} is the most: the rest waits for tomorrow", orgId, spent, most);
        return false;
    }
}
