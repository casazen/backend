using System.Linq.Expressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>Who sees and who changes a flow and its runs, in one place for the lists, the details and the actions.</summary>
internal static class AgentFlowRules
{
    public static bool CanSee(AgentFlow flow, string userId, AgentReach reach) =>
        reach.IsAdministrator || reach.PropertyIds is null || flow.CreatedByUserId == userId || flow.OwnerUserId == userId
        || (flow.PropertyIds is { Length: > 0 } houses && reach.ReachesAll(houses));

    public static bool CanEdit(AgentFlow flow, string userId, AgentReach reach) => reach.IsAdministrator || flow.CreatedByUserId == userId || flow.OwnerUserId == userId;

    // Who sees the house of a case sees its run, also when the flow works on more houses than theirs.
    public static bool CanSee(AgentRun run, AgentFlow flow, string userId, AgentReach reach) =>
        reach.PropertyIds is null || (run.PropertyId is { } house ? reach.Reaches(house) : CanSee(flow, userId, reach));

    public static AgentExecutionLimits LimitsOf(AgentFlow flow, AgentFlowDefinition definition, IReadOnlyList<string> tools, bool dryRun)
    {
        var limits = definition.Limits ?? new AgentFlowLimits();
        return new AgentExecutionLimits(
            limits.MaxSteps,
            limits.MaxTokens,
            flow.MaxAmount,
            limits.Currency,
            dryRun ? AgentAutonomy.TestOnly : flow.Autonomy,
            tools,
            flow.PropertyIds);
    }

    /// <summary>Another step says what to do when this one ends like this: the flow has its own answer, and the default one does not apply.</summary>
    public static bool IsLookedAt(AgentFlowDefinition definition, string key, AgentStepOutcome outcome) =>
        definition.Steps.Any(step => step.When is { } when && AgentFlowCondition.Parse(when) is var condition && condition.StepKey == key && condition.StepOutcome == outcome);

    public static Expression<Func<AgentRun, bool>> IsActive { get; } = run =>
        run.Status == AgentRunStatus.Running || run.Status == AgentRunStatus.Waiting || run.Status == AgentRunStatus.WaitingPerson;
}
