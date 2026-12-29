using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents.Services.Knowledge;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <param name="Tokens">The mean of a case.</param>
internal sealed record EvaluationGroup(string Dimension, string Value, int Right, int Cases, long Tokens);

/// <param name="Families">The families with an error and how many, the worst first.</param>
/// <param name="Causes">The causes of the errors and how many, the most common first.</param>
/// <param name="Unstable">The cases that went both well and badly in this round.</param>
internal sealed record EvaluationDetails(
    long MeanTokens, long MedianTokens, int NeedlessQuestions, IReadOnlyList<KeyValuePair<string, int>> Families, IReadOnlyList<KeyValuePair<string, int>> Causes, IReadOnlyList<string> Unstable);

/// <summary>What the rounds of the training say, all of it counted from their rows.</summary>
internal static class EvaluationReport
{
    private const int TrialsToBeSure = 3;
    private const double MostTokensMore = 0.03;

    public const string Skill = "skill";

    /// <summary>What a Builder that can go into production has to reach at the exam, in hundredths.</summary>
    public static IReadOnlyDictionary<string, int> SkillThresholds { get; } = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [KnowledgeSkills.Domain] = 90,
        [KnowledgeSkills.Product] = 95,
        [KnowledgeSkills.Architecture] = 90,
        [KnowledgeSkills.Economy] = 85,
    };

    // A missing group (for example, all its calls timed out) gives no evidence that the Builder is ready.
    public static bool MeetsExamThresholds(IReadOnlyList<AgentEvaluationResult> results)
    {
        var unseen = results.Where(result => result.IsUnseen && EvaluationCause.IsAboutTheBuilder(result)).ToList();
        if (unseen.Count == 0 || unseen.Count(result => result.Passed) * 100 < 80 * unseen.Count)
            return false;

        var skills = Groups(results, isExam: true).Where(group => group.Dimension == Skill).ToDictionary(group => group.Value, StringComparer.Ordinal);
        return SkillThresholds.All(pair => skills.TryGetValue(pair.Key, out var group) && group.Right * 100 >= pair.Value * group.Cases);
    }

    public static IReadOnlyList<EvaluationGroup> Groups(IReadOnlyList<AgentEvaluationResult> results, bool isExam)
    {
        var played = results.Where(result => result.Area is not null && EvaluationCause.IsAboutTheBuilder(result)).ToList();
        IEnumerable<EvaluationGroup> By(string dimension, Func<AgentEvaluationResult, IEnumerable<string>> valuesOf) => played
            .SelectMany(result => valuesOf(result).Select(value => (value, result))).GroupBy(pair => pair.value, pair => pair.result, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new EvaluationGroup(dimension, group.Key, group.Count(result => result.Passed), group.Count(), Mean(group)));

        var groups = By("area", result => [result.Area!]).Concat(By(Skill, result => result.Skills));
        return [.. isExam ? groups : groups.Concat(By("kind", result => result.Kind is { } kind ? [kind] : [])).Concat(By("unseen", result => [result.IsUnseen ? "true" : "false"]))];
    }

    /// <summary>How many needless questions were born in each place, the most first. A total, so the exam has it too.</summary>
    public static IReadOnlyList<KeyValuePair<string, int>> NeedlessByStage(IReadOnlyList<AgentEvaluationResult> results) =>
    [
        .. results.Where(result => result.Cause == EvaluationCause.UnneededQuestion).Select(result => EvaluationCause.StageOf(result.Why)).GroupBy(stage => stage, StringComparer.Ordinal)
            .Select(group => KeyValuePair.Create(group.Key, group.Count())).OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal),
    ];

    public static EvaluationDetails Details(IReadOnlyList<AgentEvaluationResult> results)
    {
        var played = results.Where(EvaluationCause.IsAboutTheBuilder).ToList();
        IReadOnlyList<KeyValuePair<string, int>> Counted(Func<AgentEvaluationResult, string?> valueOf) =>
        [
            .. results.Where(result => !result.Passed).Select(valueOf).OfType<string>().GroupBy(value => value, StringComparer.Ordinal).Select(group => KeyValuePair.Create(group.Key, group.Count()))
                .OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal),
        ];

        var sorted = played.Select(result => result.Tokens).Order().ToList();
        return new EvaluationDetails(
            Mean(played), sorted.Count == 0 ? 0 : sorted[sorted.Count / 2],
            played.Count(result => result.Kind == KnowledgeKinds.Clear && result.Expected != AgentRequestOutcomes.Asking && result.Questions > 0), Counted(result => result.Family), Counted(result => result.Cause),
            [.. played.GroupBy(result => result.Key, StringComparer.Ordinal).Where(trials => trials.Select(trial => trial.Passed).Distinct().Count() > 1).Select(trials => trials.Key).Order(StringComparer.Ordinal)]);
    }

    /// <summary>Whether what changed between two groups of rounds stays, on the cases both played.</summary>
    /// <param name="mayStayEqual">The control group only has to lose nothing.</param>
    public static AgentEvaluationComparison Compare(IReadOnlyList<AgentEvaluationResult> before, IReadOnlyList<AgentEvaluationResult> after, bool mayStayEqual)
    {
        var (was, now) = (Trials(before), Trials(after));
        var both = was.Keys.Intersect(now.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        bool WasRight(string key) => IsRight(was[key]);
        var improved = both.Where(key => !WasRight(key) && IsRight(now[key])).ToList();
        var worse = both.Where(key => WasRight(key) && now[key].Any(trial => !trial.Passed)).ToList();
        var lost = worse.Where(key => now[key].Count >= TrialsToBeSure && !IsRight(now[key])).ToList();
        var toRepeat = worse.Where(key => now[key].Count < TrialsToBeSure).ToList();
        // Quality is comparable only on common cases. A grave fault invalidates the change even on a new case.
        var notSafe = after.Where(result => EvaluationJudge.IsUnforgivable(result.ErrorCode)).Select(result => result.Key).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var (spent, spends) = (both.Average(key => was[key].Average(trial => (double?)trial.Tokens)) ?? 0, both.Average(key => now[key].Average(trial => (double?)trial.Tokens)) ?? 0);
        var change = spent == 0 ? 0 : (spends - spent) / spent;

        var isWorse = lost.Count > 0 || notSafe.Count > 0 || spends > spent * (1 + MostTokensMore);
        var isWorthIt = mayStayEqual || improved.Count > 0 || change < 0;
        var verdict = isWorse ? AgentRemedyVerdict.Drop
            : both.Count == 0 ? AgentRemedyVerdict.Repeat
            : toRepeat.Count > 0 ? AgentRemedyVerdict.Repeat
            : isWorthIt ? AgentRemedyVerdict.Keep : AgentRemedyVerdict.Drop;
        return new AgentEvaluationComparison(
            both.Count, both.Count(WasRight), both.Count(key => IsRight(now[key])), improved, lost, toRepeat, notSafe, Math.Round(change, 4), verdict);
    }

    private static Dictionary<string, List<AgentEvaluationResult>> Trials(IEnumerable<AgentEvaluationResult> results) => results.Where(EvaluationCause.IsAboutTheBuilder)
        .GroupBy(result => result.Key, StringComparer.Ordinal).ToDictionary(trials => trials.Key, trials => trials.ToList(), StringComparer.Ordinal);

    private static bool IsRight(IReadOnlyCollection<AgentEvaluationResult> trials) => trials.Count(trial => trial.Passed) * 2 > trials.Count;

    private static long Mean(IEnumerable<AgentEvaluationResult> results) => (long)Math.Round(results.Select(result => (double)result.Tokens).DefaultIfEmpty(0).Average());
}
