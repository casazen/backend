using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Options;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// What the improvement and the update of the flows may cost an organization. Nobody asked for that work, so it never takes the credit of the work somebody did ask for. It is counted on
/// the ledger of the tokens, which is always kept: the list of the calls exists only where somebody turned the observation on.
/// </summary>
public sealed class AgentUpkeepBudget(AppDbContext db, TimeProvider clock, IOptions<AgentImprovementOptions> options, ILogger<AgentUpkeepBudget> logger)
{
    /// <summary>What a comparison of two versions may cost when nothing was spent: the share of one day stays for the updates of the flows, which cannot wait for the days to pass.</summary>
    public long? MostForAComparison => options.Value.MaxTokensPerDay <= 0 ? null : (long)options.Value.MaxTokensPerDay * (Days - 1);

    private int Days => Math.Max(1, options.Value.BudgetDays);

    public async Task<bool> HasRoomAsync(Guid orgId, CancellationToken ct)
    {
        if (await LeftAsync(orgId, ct) is not <= 0)
            return true;

        logger.LogInformation(
            "Org {OrgId} used in the last {Days} days all the {Limit} tokens it may spend on the improvement and the update of its flows: the rest waits", orgId, Days, (long)options.Value.MaxTokensPerDay * Days);
        return false;
    }

    /// <returns>What is left to spend, <c>null</c> when nothing limits it.</returns>
    public async Task<long?> LeftAsync(Guid orgId, CancellationToken ct)
    {
        var most = options.Value.MaxTokensPerDay;
        if (most <= 0)
            return null;

        var today = clock.TodayInRomeAsDateOnly();
        return (long)most * Days - await AgentTokenLedger.SpentAsync(db, orgId, AgentTokenPurposes.Updates, today.AddDays(1 - Days), today, ct);
    }

    /// <returns>What a comparison that starts now may cost, <c>null</c> when nothing limits it.</returns>
    public async Task<long?> LeftForAComparisonAsync(Guid orgId, CancellationToken ct) =>
        await LeftAsync(orgId, ct) is { } left ? left - (Days > 1 ? options.Value.MaxTokensPerDay : 0) : null;
}
