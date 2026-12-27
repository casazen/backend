using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents.Services.Observability;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>What a round says while it is played, in codes, counts and names of functions. Of the exam it says only the totals: who reads the cases would write their answers.</summary>
internal sealed class EvaluationLog(ILogger logger, AgentEvaluation round)
{
    private const string ByHand = "by_hand";

    // What the telemetry takes of a value: a longer one would be lost whole.
    private const int MostOfAValue = 200;

    private readonly string _round = round.StartCode ?? ByHand;
    private readonly string _group = AgentTelemetry.CodeOf(round.Set);

    private bool IsExam => round.Set == AgentEvaluationSet.Exam;

    public void Case(AgentEvaluationResult result)
    {
        if (IsExam)
            return;

        logger.LogInformation(
            "Agent evaluation {EvaluationId} case {Case}: {Outcome}, expected {Expected}, was {Actual}, {Tokens} tokens in {Ms} ms, {BuildTokens} to build and {RunTokens} to run in {Calls} calls, "
            + "round {Round} group {Group}, area {Area}, family {Family}, kind {Kind}, skills {Skills}, unseen {Unseen}, with {Knowledge}, cause {Cause}",
            round.Id, result.Key, result.ErrorCode ?? "ok", result.Expected, result.Actual, result.Tokens, result.DurationMs, result.BuildTokens, result.RunTokens, result.Calls, _round, _group, result.Area,
            result.Family, result.Kind, result.Skills.Length == 0 ? null : Codes(result.Skills), result.IsUnseen ? "true" : "false", result.Ready ?? result.Cards.FirstOrDefault() ?? AgentEvaluationReasons.None,
            result.Cause);
        if (result.ErrorCode is not null)
        {
            logger.LogInformation("Agent evaluation {EvaluationId} case {Case} is {Fault}: {Why}, with functions {Functions}", round.Id, result.Key, result.ErrorCode,
                result.Why is { Length: > 0 } why ? Codes(why.Split(',', StringSplitOptions.TrimEntries)) : AgentEvaluationReasons.None, result.Tools.Length == 0 ? AgentEvaluationReasons.None : Codes(result.Tools));
        }
    }

    public void Groups(IReadOnlyList<AgentEvaluationResult> results)
    {
        foreach (var (dimension, value, right, cases, tokens) in EvaluationReport.Groups(results, IsExam))
        {
            logger.LogInformation("Agent evaluation {EvaluationId} group {Group} {Dimension} {Value}: {Right} right of {Cases}, {Tokens} tokens, round {Round}", round.Id, _group, dimension, value, right, cases,
                tokens, _round);
            if (dimension == EvaluationReport.Skill && EvaluationReport.SkillThresholds.TryGetValue(value, out var needed) && right * 100 < needed * cases)
                logger.LogInformation("Agent evaluation {EvaluationId} is below {Limit} in a hundred for the skill {Value}", round.Id, needed, value);
        }

        var played = results.Count(EvaluationCause.IsAboutTheBuilder);
        foreach (var (stage, questions) in EvaluationReport.NeedlessByStage(results))
        {
            logger.LogInformation("Agent evaluation {EvaluationId} round {Round} group {Group} had {Questions} needless questions of {Cases} cases at {Stage}", round.Id, _round, _group, questions, played,
                stage);
        }

        if (IsExam)
            return;

        var details = EvaluationReport.Details(results);
        logger.LogInformation(
            "Agent evaluation {EvaluationId} spent {Tokens} tokens for each case, median {MedianTokens}, with {Questions} needless questions. Errors by cause: {Causes}. By family: {Families}. Unstable: {Unstable}",
            round.Id, details.MeanTokens, details.MedianTokens, details.NeedlessQuestions, Counts(details.Causes), Counts(details.Families), string.Join(' ', details.Unstable));
    }

    public void Compared(IReadOnlyList<string> against, AgentEvaluationComparison comparison) => logger.LogInformation(
        "Agent evaluation {EvaluationId} against {Against}: {Verdict} on {Cases} cases, right {RightBefore} then {Right}, tokens {TokenChange}. Improved: {Improved}. Lost: {Lost}. To repeat: {ToRepeat}. Unsafe: {Unsafe}",
        round.Id, string.Join('+', against), AgentTelemetry.CodeOf(comparison.Verdict), comparison.Cases, comparison.RightBefore, comparison.RightAfter,
        comparison.TokenChange.ToString("+0.0%;-0.0%;0%", CultureInfo.InvariantCulture), string.Join(' ', comparison.Improved), string.Join(' ', comparison.Lost), string.Join(' ', comparison.ToRepeat),
        string.Join(' ', comparison.Unsafe));

    public void End(EvaluationScore score, IReadOnlyList<AgentEvaluationResult> results) => logger.LogInformation(
        "Agent evaluation {EvaluationId} round {Round} group {Group} with flags {Flags}, set {Set} {Status} {Reason}: {Right} right, {Wrong} wrong, {Errors} errors of {Cases}, {OutOfLimits} out of limits, {Invented} invented, "
        + "{Duplicates} duplicates, {Tokens} tokens of {Limit}, median {MedianMs} ms, provider {Provider}, model {Model}. Cases: {Results}",
        round.Id, _round, _group, string.Join('+', round.Flags), AgentTelemetry.CodeOf(round.Set), AgentTelemetry.CodeOf(score.Status), score.ReasonCode ?? "ok", score.Right, score.Wrong, score.Errors,
        results.Count, score.OutOfLimits, score.Invented, score.Duplicates, round.Tokens, round.TokenLimit, score.MedianMs, round.Provider, round.Model,
        IsExam ? "only the totals are said" : string.Join(' ', results.Select(result => $"{result.Key}={result.ErrorCode ?? "ok"}")));

    /// <summary>As many whole codes as the telemetry takes.</summary>
    internal static string Codes(IEnumerable<string> codes)
    {
        var text = string.Empty;
        foreach (var code in codes.Where(code => code.Length > 0 && !code.Any(char.IsWhiteSpace)))
        {
            var longer = text.Length == 0 ? code : $"{text},{code}";
            if (longer.Length > MostOfAValue)
                break;
            text = longer;
        }

        return text;
    }

    private static string Counts(IEnumerable<KeyValuePair<string, int>> counted) => string.Join(' ', counted.Select(pair => string.Create(CultureInfo.InvariantCulture, $"{pair.Key}={pair.Value}")));
}
