using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// One control on the state of a case, by code (<c>cleaning.completed</c>). It reads the data of CasaZen and changes nothing. A flow names it in <c>goal.checks</c>, in the
/// <c>input</c> and <c>skills</c> of a <c>check</c> step, or in <c>when</c>.
/// </summary>
public interface IAgentGoalCheck
{
    string Code { get; }

    Task<AgentCheckResult> EvaluateAsync(AgentCheckContext context, CancellationToken ct);
}

/// <summary><paramref name="MaxAmount"/> is the limit of the flow, for a control on what others decided (the price a supplier wrote). No limit is <c>null</c>. <paramref name="PropertyIds"/>: the houses the flow is limited to.</summary>
public sealed record AgentCheckContext(
    Guid OrgId,
    AgentSubject Subject,
    string UserId,
    DateTime Now,
    DateTime Deadline,
    bool DryRun,
    string? StepKey = null,
    string? IdempotencyKey = null,
    decimal? MaxAmount = null,
    string? Currency = null,
    IReadOnlyList<Guid>? PropertyIds = null,
    DateTime? StartedAt = null)
{
    /// <summary>
    /// A try of the flow on a case of the past, with no run: a control may look at what is over as it was before. A run that only simulates what it writes, and the page of a
    /// run, look at the case as it is, and <see cref="DryRun"/> is true for them too.
    /// </summary>
    public bool IsTrial { get; init; }

    /// <summary><see cref="AgentStepContext.WorkedOnAJob"/> of the step.</summary>
    public bool WorkedOnAJob { get; init; }
}

/// <summary>
/// <see cref="Passed"/> is <c>null</c> while it cannot be told yet: the run waits instead of refusing the work. <see cref="LookAgainAt"/> is the moment the answer changes by itself,
/// when the control knows it (the hour an answer was due): the run does not have to wait for its next look.
/// </summary>
public sealed record AgentCheckResult(bool? Passed, string ReasonCode, IReadOnlyList<AgentEvidence>? Evidence = null, int Tokens = 0, DateTime? LookAgainAt = null)
{
    /// <summary>What the person reads of the answer («5 foto su 5»). It is shown, and never goes into the output an agent reads.</summary>
    public IReadOnlyDictionary<string, string>? Facts { get; init; }

    public static AgentCheckResult Yes(string reasonCode = AgentReasons.CheckPassed) => new(true, reasonCode);

    public static AgentCheckResult No(string reasonCode) => new(false, reasonCode);

    public static AgentCheckResult NotYet(string reasonCode) => new(null, reasonCode);
}

public interface IAgentGoalCheckCatalog
{
    IReadOnlyCollection<string> Codes { get; }

    IAgentGoalCheck? Find(string code);
}
