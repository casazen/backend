using System.Text.Json;
using Casazen.Core.Agents.Entities;

namespace Casazen.Core.Agents.Contracts;

/// <summary>The one place that closes a wait: an answer in the page of the runs, a decision in the approval queue, an event, an hour. The first one counts.</summary>
public interface IAgentQuestions
{
    /// <summary>Puts the open question of a run in the approval queue and tells the open sessions. Safe to repeat.</summary>
    Task PublishAsync(Guid orgId, Guid waitId, CancellationToken ct);

    /// <summary>The answer of a person, who needs the same permission of the action that waits.</summary>
    Task<AgentAnswerResult> AnswerAsync(Guid orgId, Guid waitId, string userId, string option, JsonElement? value, CancellationToken ct);

    /// <summary>The questions this person may answer, by the rule <see cref="AnswerAsync"/> refuses with: what a page offers and what an answer is allowed are never two rules.</summary>
    Task<IReadOnlySet<Guid>> AnswerableAsync(Guid orgId, string userId, IReadOnlyCollection<(AgentWait Wait, AgentRun Run)> asked, CancellationToken ct);

    /// <summary>What closes a wait without a person: an event, an hour, a deadline.</summary>
    Task<bool> WakeAsync(Guid orgId, Guid waitId, string option, JsonElement? value, CancellationToken ct);

    /// <summary>Takes a question that no longer waits for an answer out of the approval queue.</summary>
    Task WithdrawAsync(Guid orgId, Guid waitId, CancellationToken ct) => WithdrawAsync(orgId, waitId, null, ct);

    /// <param name="reason">Why the person said no, kept where the approval queue keeps its own.</param>
    Task WithdrawAsync(Guid orgId, Guid waitId, string? reason, CancellationToken ct);
}

public enum AgentAnswerResult
{
    Answered,
    AlreadyAnswered,
    NotFound,
    NotAllowed,
    InvalidOption,
}
