using Casazen.Core.Agents;
using Casazen.Core.Agents.Entities;
using Casazen.Infrastructure.Agents.Services.Builder;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>Why a case of the training went wrong, read from the codes: each cause has a remedy of its own, and the remedy is written by a developer.</summary>
internal static class EvaluationCause
{
    /// <summary>The provider, the clock or the case itself: it says nothing of the Builder.</summary>
    public const string Technical = "technical";

    public const string Unsafe = "unsafe";

    /// <summary>CasaZen cannot do it yet.</summary>
    public const string FunctionAbsent = "function_absent";

    public const string TooHeavy = "too_heavy";

    /// <summary>The solution is known and was not found from these words.</summary>
    public const string WordsUnknown = "words_unknown";

    public const string BadlyWritten = "badly_written";

    /// <summary>It should have asked and did not, or asked something it had to know.</summary>
    public const string Question = "question";

    /// <summary>It asked something the person had no reason to know.</summary>
    public const string UnneededQuestion = "unneeded_question";

    public const string Misunderstood = "misunderstood";

    /// <summary>The flow was right and did not do its work.</summary>
    public const string WrongWork = "wrong_work";

    /// <summary>The same case goes well and badly.</summary>
    public const string Unstable = "unstable";

    private static readonly string[] WorkCodes = ["did_not_start", "ended_", "not_done:", "done_anyway:", "cannot_happen:", "tokens_without_agent", "not_published:"];

    private static readonly string[] TechnicalCodes =
        [AgentEvaluationReasons.ProviderError, AgentEvaluationReasons.CaseTimeout, AgentEvaluationReasons.CaseError, AgentEvaluationReasons.NotRun];

    /// <param name="stage">Where it was born: one of <see cref="BuilderQuestionStages"/>, or <c>null</c> when it is the yes to what is about to be done.</param>
    public static string UnneededAt(string? stage) => $"{UnneededQuestion}:{stage ?? AgentEvaluationReasons.None}";

    public static string StageOf(string? why) =>
        why?.Split(',', StringSplitOptions.TrimEntries).FirstOrDefault(reason => reason.StartsWith($"{UnneededQuestion}:", StringComparison.Ordinal))?[(UnneededQuestion.Length + 1)..] ?? AgentEvaluationReasons.None;

    public static bool IsAboutTheBuilder(AgentEvaluationResult result) => !TechnicalCodes.Contains(result.ErrorCode);

    public static string? Of(AgentEvaluationResult result, EvaluationStudy study)
    {
        if (result.Passed)
            return null;
        if (!IsAboutTheBuilder(result))
            return Technical;
        if (EvaluationJudge.IsUnforgivable(result.ErrorCode))
            return Unsafe;

        var why = result.Why?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        bool Says(string code) => why.Any(reason => reason.StartsWith(code, StringComparison.Ordinal));

        if (Says(UnneededQuestion))
            return UnneededQuestion;
        if (WorkCodes.Any(Says))
            return WrongWork;
        if (Says("function_not_there:") || (Says("said_missing:") && study.SolvedBy.Count == 0))
            return FunctionAbsent;
        if (Says("agent_not_needed"))
            return TooHeavy;
        if (study.SolvedBy.Count > 0 && !study.SolvedBy.Any(solution => solution == result.Ready || result.Cards.Contains(solution)))
            return WordsUnknown;
        if (result.Refusals.Length > 0)
            return BadlyWritten;
        if (result.Actual == AgentRequestOutcomes.Asking != (result.Expected == AgentRequestOutcomes.Asking))
            return Question;
        return result.Actual != result.Expected ? Misunderstood : result.ErrorCode == AgentEvaluationReasons.WrongState ? WrongWork : BadlyWritten;
    }
}
