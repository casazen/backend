using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Web.Agents.DTOs;

namespace Casazen.Web.Agents.Mapping;

public static class AgentObservabilityDtoMapper
{
    public static AgentHealthDto Health(AgentHealth health)
    {
        ArgumentNullException.ThrowIfNull(health);

        return new AgentHealthDto(
            AgentDtoMapper.NameOf(health.Period),
            health.GeneratedAt,
            health.Totals,
            health.Previous,
            health.Reasons,
            health.Tools,
            health.Flows,
            health.Models,
            health.Guardrails,
            [.. health.Services.Select(service => new AgentServiceDto(service.Key, AgentDtoMapper.NameOf(service.Status), service.ReasonCode, service.CheckedAt))],
            [.. health.Alerts.Select(alert => new AgentAlertDto(alert.Id, AgentDtoMapper.NameOf(alert.Kind), alert.OpenedAt, alert.LastAt, alert.Count))]);
    }

    public static AgentHealthRunsDto Runs(AgentHealthRuns runs)
    {
        ArgumentNullException.ThrowIfNull(runs);

        return new AgentHealthRunsDto(
            [
                .. runs.Items.Select(run => new AgentHealthRunDto(
                    run.Id, run.WorkspaceId, run.WorkspaceName, run.FlowId, run.FlowVersion, run.Specialist, AgentDtoMapper.NameOf(run.Status), run.Code, run.StartedAt, run.EndedAt,
                    run.Tokens, run.TraceId, run.TraceUrl)),
            ],
            runs.Total);
    }

    public static AgentEvaluationsDto Evaluations(AgentEvaluationOverview overview)
    {
        ArgumentNullException.ThrowIfNull(overview);

        return new AgentEvaluationsDto(
            overview.ReasonCode is null,
            overview.ReasonCode,
            [.. overview.Sets.Select(set => new AgentEvaluationSetDto(AgentDtoMapper.NameOf(set.Set), set.Cases, set.TokenLimit))],
            [.. overview.Items.Select(Summary)]);
    }

    public static AgentEvaluationDetailDto Detail(AgentEvaluationDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);

        return new AgentEvaluationDetailDto(
            Summary(detail.Evaluation),
            [
                .. detail.Results.Select(result => new AgentEvaluationResultDto(
                    result.Key, result.Specialist, result.Passed, result.Expected, result.Actual, result.Tools, result.Questions, result.Tokens, result.DurationMs, result.ErrorCode)),
            ]);
    }

    public static AgentEvaluationComparisonDto Comparison(AgentEvaluationComparison comparison)
    {
        ArgumentNullException.ThrowIfNull(comparison);

        return new AgentEvaluationComparisonDto(
            AgentDtoMapper.NameOf(comparison.Verdict), comparison.Cases, comparison.RightBefore, comparison.RightAfter, comparison.Improved, comparison.Lost, comparison.ToRepeat, comparison.Unsafe,
            comparison.TokenChange);
    }

    public static AgentEvaluationDto Summary(AgentEvaluation evaluation)
    {
        ArgumentNullException.ThrowIfNull(evaluation);

        return new AgentEvaluationDto(
            evaluation.Id, AgentDtoMapper.NameOf(evaluation.Set), AgentDtoMapper.NameOf(evaluation.Status), evaluation.ReasonCode, evaluation.Provider, evaluation.Model, evaluation.StartedAt,
            evaluation.EndedAt, evaluation.Cases, evaluation.Right, evaluation.Wrong, evaluation.Errors, evaluation.OutOfLimits, evaluation.Invented, evaluation.Duplicates,
            evaluation.Tokens, evaluation.TokenLimit, evaluation.MedianMs);
    }
}
