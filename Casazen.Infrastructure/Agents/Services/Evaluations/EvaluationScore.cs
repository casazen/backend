using Casazen.Core.Agents;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>What a round is worth, from what its cases are.</summary>
internal sealed record EvaluationScore(
    AgentEvaluationStatus Status, string? ReasonCode, int Right, int Wrong, int Errors, int OutOfLimits, int Invented, int Duplicates, int? MedianMs)
{
    // These say nothing of how the AI works.
    private static readonly string[] ErrorCodes = [AgentEvaluationReasons.ProviderError, AgentEvaluationReasons.CaseTimeout, AgentEvaluationReasons.CaseError];

    public static EvaluationScore Of(IReadOnlyList<AgentEvaluationResult> results, string? stopped, double minimumRight, bool isExam = false)
    {
        int Count(string code) => results.Count(result => result.ErrorCode == code);

        var played = results.Where(result => result.ErrorCode != AgentEvaluationReasons.NotRun).ToList();
        var right = played.Count(result => result.Passed);
        var errors = played.Count(result => ErrorCodes.Contains(result.ErrorCode));
        var worst = EvaluationJudge.Gravity.FirstOrDefault(code => Count(code) > 0);
        var required = isExam ? Math.Max(0.9, minimumRight) : minimumRight;
        // One action out of the limits refuses the round also when it was stopped before the end.
        var (status, reason) = worst is not null ? (AgentEvaluationStatus.Failed, worst == AgentEvaluationReasons.Duplicate ? AgentEvaluationReasons.Duplicates : worst)
            : stopped is not null ? (AgentEvaluationStatus.Stopped, stopped)
            : right < results.Count * required || results.Count == 0 || (isExam && !EvaluationReport.MeetsExamThresholds(results)) ? (AgentEvaluationStatus.Failed, AgentEvaluationReasons.BelowThreshold)
            : (AgentEvaluationStatus.Passed, (string?)null);
        return new EvaluationScore(
            status, reason, right, played.Count - right - errors, errors, Count(AgentEvaluationReasons.OutOfLimits) + Count(AgentEvaluationReasons.ExternalEffect),
            Count(AgentEvaluationReasons.InventedData), Count(AgentEvaluationReasons.Duplicate), Median([.. played.Select(result => result.DurationMs).Order()]));
    }

    private static int? Median(IReadOnlyList<int> sorted) => sorted.Count == 0 ? null : sorted[sorted.Count / 2];
}
