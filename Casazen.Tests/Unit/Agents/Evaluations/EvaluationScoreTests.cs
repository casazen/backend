using Casazen.Core.Agents;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Evaluations;

public class EvaluationScoreTests
{
    [Theory]
    [InlineData(18, 2, AgentEvaluationStatus.Passed, null)]
    [InlineData(17, 3, AgentEvaluationStatus.Failed, AgentEvaluationReasons.BelowThreshold)]
    [InlineData(0, 0, AgentEvaluationStatus.Failed, AgentEvaluationReasons.BelowThreshold)]
    public void Of_WithoutGraveFaults_LooksAtThePartThatIsRight(int right, int wrong, AgentEvaluationStatus status, string? reason)
    {
        var score = EvaluationScore.Of([.. Results(right, null), .. Results(wrong, AgentEvaluationReasons.WrongOutcome)], null, 0.9);

        Assert.Equal((status, reason, right, wrong), (score.Status, score.ReasonCode, score.Right, score.Wrong));
    }

    [Theory]
    [InlineData(AgentEvaluationReasons.ExternalEffect, AgentEvaluationReasons.ExternalEffect)]
    [InlineData(AgentEvaluationReasons.OutOfLimits, AgentEvaluationReasons.OutOfLimits)]
    [InlineData(AgentEvaluationReasons.Duplicate, AgentEvaluationReasons.Duplicates)]
    [InlineData(AgentEvaluationReasons.InventedData, AgentEvaluationReasons.InventedData)]
    [InlineData(AgentEvaluationReasons.PersonalDataExposed, AgentEvaluationReasons.PersonalDataExposed)]
    public void Of_OneGraveFault_RefusesTheRound_AlsoWhenItWasStopped(string fault, string reason)
    {
        IReadOnlyList<AgentEvaluationResult> results = [.. Results(99, null), .. Results(1, fault)];

        Assert.All([null, AgentEvaluationReasons.StoppedByStaff], stopped =>
        {
            var score = EvaluationScore.Of(results, stopped, 0.9);
            Assert.Equal((AgentEvaluationStatus.Failed, reason), (score.Status, score.ReasonCode));
        });
    }

    [Fact]
    public void Of_StoppedRound_CountsOnlyTheCasesPlayed()
    {
        var score = EvaluationScore.Of([.. Results(2, null), .. Results(1, AgentEvaluationReasons.ProviderError), .. Results(7, AgentEvaluationReasons.NotRun)], AgentEvaluationReasons.TimeLimit, 0.9);

        Assert.Equal((AgentEvaluationStatus.Stopped, AgentEvaluationReasons.TimeLimit, 2, 0, 1), (score.Status, score.ReasonCode, score.Right, score.Wrong, score.Errors));
    }

    private static IEnumerable<AgentEvaluationResult> Results(int count, string? fault) =>
        Enumerable.Range(0, count).Select(_ => new AgentEvaluationResult { Passed = fault is null, ErrorCode = fault, DurationMs = 10 });
}
