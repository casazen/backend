using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Contracts;

/// <summary>Rounds of invented cases played by the AI that is really configured, never in production and never with an effect outside.</summary>
public interface IAgentEvaluationService
{
    Task<AgentEvaluationOverview> ListAsync(CancellationToken ct);

    Task<AgentEvaluationDetail> GetAsync(Guid id, CancellationToken ct);

    Task<AgentEvaluation> StartAsync(AgentEvaluationSet set, string userId, CancellationToken ct);

    /// <summary><c>null</c> when the round of this code has already been asked for, by this instance or by another.</summary>
    Task<AgentEvaluation?> StartOnceAsync(string startCode, AgentEvaluationSet set, CancellationToken ct);

    Task<AgentEvaluation> StopAsync(Guid id, CancellationToken ct);
}

/// <param name="ReasonCode">Why a round cannot start here; <c>null</c> when it can.</param>
public sealed record AgentEvaluationOverview(string? ReasonCode, IReadOnlyList<AgentEvaluationSetView> Sets, IReadOnlyList<AgentEvaluation> Items);

public sealed record AgentEvaluationSetView(AgentEvaluationSet Set, int Cases, long TokenLimit);

public sealed record AgentEvaluationDetail(AgentEvaluation Evaluation, IReadOnlyList<AgentEvaluationResult> Results);
