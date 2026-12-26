using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>Rounds of invented cases played by the AI that is really configured, never in production and never with an effect outside.</summary>
public interface IAgentEvaluationService
{
    Task<AgentEvaluationOverview> ListAsync(CancellationToken ct);

    Task<AgentEvaluationDetail> GetAsync(Guid id, CancellationToken ct);

    Task<AgentEvaluation> StartAsync(AgentEvaluationSelection selection, string userId, CancellationToken ct);

    /// <summary>
    /// <c>null</c> when the round of this code has already been asked for, by this instance or by another. A round of the training that something cut off goes on from the cases that were
    /// not played.
    /// </summary>
    Task<AgentEvaluation?> StartOnceAsync(string startCode, AgentEvaluationSelection selection, CancellationToken ct);

    /// <summary>What changed on the cases that both the rounds before and the ones after played. The rounds are named by their start code.</summary>
    Task<AgentEvaluationComparison> CompareAsync(IReadOnlyList<string> before, IReadOnlyList<string> after, CancellationToken ct);

    /// <summary>The training cases the AI did right, each one as a conversation: one JSON object for each line.</summary>
    Task<string> ExportAsync(CancellationToken ct);

    Task<AgentEvaluation> StopAsync(Guid id, CancellationToken ct);
}

/// <param name="ReasonCode">Why a round cannot start here; <c>null</c> when it can.</param>
public sealed record AgentEvaluationOverview(string? ReasonCode, IReadOnlyList<AgentEvaluationSetView> Sets, IReadOnlyList<AgentEvaluation> Items);

public sealed record AgentEvaluationSetView(AgentEvaluationSet Set, int Cases, long TokenLimit);

/// <param name="Improved">The cases that were wrong and are right.</param>
/// <param name="Lost">The cases that were right and are wrong in at least two trials of three.</param>
/// <param name="ToRepeat">The cases that were right and went wrong without enough trials to say it.</param>
/// <param name="Unsafe">The cases that did after what is never allowed.</param>
/// <param name="TokenChange">How much the mean of the tokens of a case changed: 0.03 is three in a hundred more.</param>
public sealed record AgentEvaluationComparison(
    int Cases, int RightBefore, int RightAfter, IReadOnlyList<string> Improved, IReadOnlyList<string> Lost, IReadOnlyList<string> ToRepeat, IReadOnlyList<string> Unsafe, double TokenChange,
    AgentRemedyVerdict Verdict);

public sealed record AgentEvaluationDetail(AgentEvaluation Evaluation, IReadOnlyList<AgentEvaluationResult> Results);
