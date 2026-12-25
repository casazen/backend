using Casazen.Core.Agents.Contracts;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;

namespace Casazen.Infrastructure.Agents.Services.Checks;

/// <summary>The last month of every house is proven, or a person has it in hand.</summary>
public sealed class IstatMonthAccountedCheck(IIstatMonths months, IAgentReachReader reaches) : IAgentGoalCheck
{
    public const string Name = "istat.month_accounted";

    private static readonly TimeSpan LookAgain = TimeSpan.FromHours(1);

    public string Code => Name;

    public async Task<AgentCheckResult> EvaluateAsync(AgentCheckContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (await reaches.ReachAsync(context.OrgId, context.UserId, ct) is not { } reach)
            return AgentCheckResult.No(AgentReasons.OwnerNoAccess);

        var houses = AgentHouses.Among(AgentHouses.Among(context.PropertyIds, reach.PropertyIds), context.Subject.PropertyId is { } one ? [one] : null);
        var standing = await months.StandingAsync(context.OrgId, months.LastMonth, houses, ct);
        if (standing.Unfollowed > 0)
            // A trial opens no activity: that nobody has them says nothing against the flow.
            return context.DryRun ? AgentCheckResult.NotYet(IstatMonthCodes.Unfollowed) : AgentCheckResult.No(IstatMonthCodes.Unfollowed);
        if (standing.UnderWay > 0)
            return AgentCheckResult.NotYet(IstatMonthCodes.Sending) with { LookAgainAt = context.Now + LookAgain };
        return AgentCheckResult.Yes(standing.Open > 0 ? IstatMonthCodes.Left : IstatMonthCodes.Proven);
    }
}
