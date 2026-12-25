using Casazen.Core.Agents.Contracts;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Infrastructure.Agents.Tools;

namespace Casazen.Infrastructure.Agents.Services.Checks;

public abstract class ComplianceCheck(IComplianceReview reviews, IAgentReachReader reaches) : IAgentGoalCheck
{
    public abstract string Code { get; }

    public async Task<AgentCheckResult> EvaluateAsync(AgentCheckContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (await reaches.ReachAsync(context.OrgId, context.UserId, ct) is not { } reach)
            return AgentCheckResult.No(AgentReasons.OwnerNoAccess);

        var review = (await reviews.ReadAsync(context.OrgId, ct)).Of(context.PropertyIds).Of(reach.PropertyIds);
        return await JudgeAsync(context.Subject.PropertyId is { } house ? review.Of([house]) : review, context, ct);
    }

    protected abstract Task<AgentCheckResult> JudgeAsync(ComplianceReview review, AgentCheckContext context, CancellationToken ct);
}

/// <summary>Nothing for a person to look at. What still has to come is not a problem, and its reason says that it is not proven either.</summary>
public sealed class ComplianceProvenCheck(IComplianceReview reviews, IAgentReachReader reaches) : ComplianceCheck(reviews, reaches)
{
    public const string Name = "compliance.proven";

    public override string Code => Name;

    protected override Task<AgentCheckResult> JudgeAsync(ComplianceReview review, AgentCheckContext context, CancellationToken ct)
    {
        var code = ComplianceOutcome.CodeOf(review);
        return Task.FromResult(code == ComplianceAgentCodes.ToCheck ? AgentCheckResult.No(code) : AgentCheckResult.Yes(code));
    }
}

/// <summary>Every arrival has its outcome and its receipt, or somebody has its problem in hand.</summary>
public sealed class ComplianceAccountedCheck(IComplianceReview reviews, IComplianceReviewFollowUp followUp, IAgentReachReader reaches) : ComplianceCheck(reviews, reaches)
{
    public const string Name = "compliance.accounted";

    public override string Code => Name;

    protected override async Task<AgentCheckResult> JudgeAsync(ComplianceReview review, AgentCheckContext context, CancellationToken ct)
    {
        if (review.Problems.Count == 0)
            return AgentCheckResult.Yes(ComplianceOutcome.CodeOf(review));
        if (await followUp.CountUnassignedAsync(context.OrgId, review, ct) == 0)
            return AgentCheckResult.Yes(ComplianceAgentCodes.Assigned);

        // A trial opens no activity: that nobody has them says nothing against the flow.
        return context.DryRun ? AgentCheckResult.NotYet(ComplianceAgentCodes.Unassigned) : AgentCheckResult.No(ComplianceAgentCodes.Unassigned);
    }
}
