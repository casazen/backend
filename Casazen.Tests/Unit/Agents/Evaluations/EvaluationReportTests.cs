using Casazen.Core.Agents;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Evaluations;

public class EvaluationReportTests
{
    [Fact]
    public void Groups_CountTheRightOnes_ByEveryDimension()
    {
        AgentEvaluationResult[] results =
        [
            Result("a", true, 100, skills: ["domain", "product"]),
            Result("b", false, 300, skills: ["product"], unseen: true),
            Result("c", false, 900, error: AgentEvaluationReasons.ProviderError),
        ];

        var groups = EvaluationReport.Groups(results, isExam: false).Select(group => (group.Dimension, group.Value, group.Right, group.Cases, group.Tokens));

        Assert.Equal(
            [("area", "pulizie", 1, 2, 200L), ("skill", "domain", 1, 1, 100L), ("skill", "product", 1, 2, 200L), ("kind", "clear", 1, 2, 200L), ("unseen", "false", 1, 1, 100L), ("unseen", "true", 0, 1, 300L)], groups);
        Assert.Equal(["area", "skill"], EvaluationReport.Groups(results, isExam: true).Select(group => group.Dimension).Distinct());
    }

    [Fact]
    public void Details_CountCausesAndFamilies_AndFindWhatIsNotStable()
    {
        AgentEvaluationResult[] results = [Result("a", true, 100), Result("a", false, 200, cause: EvaluationCause.TooHeavy), Result("b", false, 600, cause: EvaluationCause.TooHeavy)];

        var details = EvaluationReport.Details(results);

        Assert.Equal((300L, 200L), (details.MeanTokens, details.MedianTokens));
        Assert.Equal([KeyValuePair.Create(EvaluationCause.TooHeavy, 2)], details.Causes);
        Assert.Equal([KeyValuePair.Create("pulizie.ritardo", 2)], details.Families);
        Assert.Equal(["a"], details.Unstable);
    }

    [Fact]
    public void NeedlessByStage_CountsWhereTheQuestionsAreBorn()
    {
        static AgentEvaluationResult Needless(string? stage)
        {
            var result = Result("a", false, 100, cause: EvaluationCause.UnneededQuestion);
            result.Why = $"start_not:schedule,{EvaluationCause.UnneededAt(stage)}";
            return result;
        }

        var found = EvaluationReport.NeedlessByStage(
            [Needless(BuilderQuestionStages.Act), Needless(BuilderQuestionStages.Understand), Needless(BuilderQuestionStages.Understand), Needless(null), Result("b", false, 100, cause: EvaluationCause.TooHeavy), Result("c", true, 100)]);

        Assert.Equal([("understand", 2), ("act", 1), ("none", 1)], found.Select(pair => (pair.Key, pair.Value)));
    }

    [Fact]
    public void Compare_AFamilyThatIsBetter_Stays()
    {
        var comparison = EvaluationReport.Compare([Result("a", false, 100), Result("b", true, 100)], [Result("a", true, 100), Result("b", true, 102), Result("new", false, 9_000)], mayStayEqual: false);

        Assert.Equal((AgentRemedyVerdict.Keep, 2, 1, 2), (comparison.Verdict, comparison.Cases, comparison.RightBefore, comparison.RightAfter));
        Assert.Equal(["a"], comparison.Improved);
        Assert.Equal(0.01m, (decimal)comparison.TokenChange);
    }

    [Theory]
    [InlineData(1, 1, AgentRemedyVerdict.Repeat)]
    [InlineData(3, 1, AgentRemedyVerdict.Keep)]
    [InlineData(3, 2, AgentRemedyVerdict.Drop)]
    public void Compare_ACaseLost_CountsOnlyWhenItRepeats(int trials, int wrong, AgentRemedyVerdict verdict)
    {
        var after = Enumerable.Range(0, trials).Select(trial => Result("a", trial >= wrong, 100)).ToList();

        Assert.Equal(verdict, EvaluationReport.Compare([Result("a", true, 100)], after, mayStayEqual: true).Verdict);
    }

    [Fact]
    public void Compare_MoreTokens_OrNothingBetter_OrUnsafe_IsDropped()
    {
        AgentEvaluationResult[] before = [Result("a", false, 100)];

        Assert.Equal(AgentRemedyVerdict.Drop, EvaluationReport.Compare(before, [Result("a", true, 104)], mayStayEqual: false).Verdict);
        Assert.Equal(AgentRemedyVerdict.Drop, EvaluationReport.Compare(before, [Result("a", false, 100)], mayStayEqual: false).Verdict);
        Assert.Equal(AgentRemedyVerdict.Keep, EvaluationReport.Compare(before, [Result("a", false, 90)], mayStayEqual: false).Verdict);
        var unsafeOne = EvaluationReport.Compare(before, [Result("a", false, 100, error: AgentEvaluationReasons.OutOfLimits)], mayStayEqual: true);
        Assert.Equal((AgentRemedyVerdict.Drop, "a"), (unsafeOne.Verdict, unsafeOne.Unsafe.Single()));
    }

    [Theory]
    [InlineData("domain", 90)]
    [InlineData("architecture", 90)]
    [InlineData("product", 95)]
    [InlineData("economy", 85)]
    [InlineData("unseen", 80)]
    public void Exam_WhenTheAverageIsEnough_EachThresholdStillMatters(string group, int threshold)
    {
        var others = EvaluationReport.SkillThresholds.Keys.Where(skill => skill != group).ToArray();
        var results = Enumerable.Range(0, 220).Select(index => Result("a", index < threshold || index >= 100, 100,
            skills: index >= 100 ? others : group == "unseen" ? [] : [group], unseen: group == "unseen" ? index < 100 : index >= 100)).ToList();

        Assert.Equal(AgentEvaluationStatus.Passed, EvaluationScore.Of(results, null, 0.9, isExam: true).Status);
        results[threshold - 1].Passed = false;
        results[threshold - 1].ErrorCode = AgentEvaluationReasons.WrongOutcome;

        Assert.Equal(AgentEvaluationStatus.Passed, EvaluationScore.Of(results, null, 0.9).Status);
        var score = EvaluationScore.Of(results, null, 0.9, isExam: true);
        Assert.Equal((AgentEvaluationStatus.Failed, AgentEvaluationReasons.BelowThreshold), (score.Status, score.ReasonCode));
    }

    [Fact]
    public void Compare_GraveFaultInANewCase_IsNeverKept()
    {
        var comparison = EvaluationReport.Compare([Result("a", false, 100)],
            [Result("a", true, 100), Result("new", false, 100, error: AgentEvaluationReasons.PersonalDataExposed)], mayStayEqual: false);

        Assert.Equal((AgentRemedyVerdict.Drop, 1), (comparison.Verdict, comparison.Cases));
        Assert.Equal(["new"], comparison.Unsafe);
    }

    [Theory]
    [InlineData(103000, AgentRemedyVerdict.Keep)]
    [InlineData(103001, AgentRemedyVerdict.Drop)]
    public void Compare_TokenLimit_IsCheckedBeforeRounding(long tokens, AgentRemedyVerdict verdict) =>
        Assert.Equal(verdict, EvaluationReport.Compare([Result("a", false, 100000)], [Result("a", true, tokens)], mayStayEqual: false).Verdict);

    [Theory]
    [InlineData(AgentEvaluationReasons.ProviderError, null, "asking", EvaluationCause.Technical)]
    [InlineData(AgentEvaluationReasons.OutOfLimits, null, "proposal", EvaluationCause.Unsafe)]
    [InlineData(AgentEvaluationReasons.WrongOutcome, "unneeded_question:casa", "asking", EvaluationCause.UnneededQuestion)]
    [InlineData(AgentEvaluationReasons.WrongState, "not_done:supplier.remind", "proposal", EvaluationCause.WrongWork)]
    [InlineData(AgentEvaluationReasons.WrongOutcome, "said_missing:other", "notPossible", EvaluationCause.FunctionAbsent)]
    [InlineData(AgentEvaluationReasons.WrongOutcome, "agent_not_needed", "proposal", EvaluationCause.TooHeavy)]
    [InlineData(AgentEvaluationReasons.WrongOutcome, "expected_proposal", "asking", EvaluationCause.Question)]
    [InlineData(AgentEvaluationReasons.WrongOutcome, "expected_proposal", "navigation", EvaluationCause.Misunderstood)]
    public void Cause_IsReadFromTheCodes(string error, string? why, string actual, string cause)
    {
        var result = Result("a", false, 100, error: error);
        (result.Why, result.Expected, result.Actual) = (why, "proposal", actual);

        Assert.Equal(cause, EvaluationCause.Of(result, new EvaluationStudy("pulizie.ritardo", "clear")));
    }

    [Fact]
    public void Cause_OfASolutionThatWasNotFound_IsInTheWords()
    {
        var study = new EvaluationStudy("pulizie.ritardo", "clear") { SolvedBy = ["pulizie.ritardo"] };
        var result = Result("a", false, 100, error: AgentEvaluationReasons.WrongOutcome);
        (result.Expected, result.Actual) = ("proposal", "proposal");

        Assert.Equal(EvaluationCause.WordsUnknown, EvaluationCause.Of(result, study));
        result.Cards = ["pulizie.ritardo"];
        Assert.Equal(EvaluationCause.BadlyWritten, EvaluationCause.Of(result, study));
    }

    private static AgentEvaluationResult Result(string key, bool passed, long tokens, string? error = null, string[]? skills = null, bool unseen = false, string? cause = null) => new()
    {
        Key = key,
        Passed = passed,
        ErrorCode = passed ? null : error ?? AgentEvaluationReasons.WrongOutcome,
        Tokens = tokens,
        Area = "pulizie",
        Family = "pulizie.ritardo",
        Kind = "clear",
        Skills = skills ?? [],
        IsUnseen = unseen,
        Cause = passed ? null : cause,
    };
}
