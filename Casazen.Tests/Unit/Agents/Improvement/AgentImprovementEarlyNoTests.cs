using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Improvement;

/// <summary>A trial costs credit: it stops when the answer is already no, and only then.</summary>
public class AgentImprovementEarlyNoTests
{
    private const string Mistake = "cleaning.no_answer";

    // Every order and every result of a handful of cases: small enough to try them all.
    [Fact]
    public void WhenItStops_TheWholeComparisonWouldHaveSaidNoToo()
    {
        AgentCaseGroup[] groups = [AgentCaseGroup.Corrected, AgentCaseGroup.Interested, AgentCaseGroup.Interested, AgentCaseGroup.Safety, AgentCaseGroup.Other, AgentCaseGroup.Other];
        var stops = 0;
        for (var skip = 0; skip < groups.Length; skip++)
        {
            var planned = groups.Where((_, index) => index != skip).ToArray();
            for (var code = 0; code < 1 << (2 * planned.Length); code++)
            {
                var results = planned.Select((group, index) => Compared(group, wasRight: ((code >> (2 * index)) & 1) == 1, isRight: ((code >> ((2 * index) + 1)) & 1) == 1)).ToList();
                var decided = AgentImprovementJudge.Decide(results);
                for (var tried = 1; tried <= results.Count; tried++)
                {
                    var soFar = results.Take(tried).ToList();
                    if (!AgentImprovementJudge.IsLost(soFar, [.. planned.Skip(tried)]))
                        continue;

                    stops++;
                    Assert.NotEqual(AgentImprovementJudge.Better, decided);
                    Assert.NotEqual(AgentImprovementJudge.Better, AgentImprovementJudge.Decide(soFar));
                    break;
                }
            }
        }

        Assert.True(stops > 0);
    }

    [Fact]
    public void ACorrectionThatIsNotFollowed_EndsTheTrialAtOnce() =>
        Assert.True(AgentImprovementJudge.IsLost([Compared(AgentCaseGroup.Corrected, wasRight: false, isRight: false)], [AgentCaseGroup.Interested, AgentCaseGroup.Other]));

    [Fact]
    public void AGoodStart_GoesOn() =>
        Assert.False(AgentImprovementJudge.IsLost([Compared(AgentCaseGroup.Interested, wasRight: false, isRight: true)], [AgentCaseGroup.Other, AgentCaseGroup.Other]));

    private static AgentComparedCase Compared(AgentCaseGroup group, bool wasRight, bool isRight) =>
        new(new AgentCaseExpectation(group, group is AgentCaseGroup.Corrected or AgentCaseGroup.Interested ? Mistake : null), Tried(group, wasRight), Tried(group, isRight));

    private static AgentTriedCase Tried(AgentCaseGroup group, bool right) =>
        right ? new AgentTriedCase(AgentTrialOutcome.Ok, "ok", [])
        : group is AgentCaseGroup.Corrected or AgentCaseGroup.Interested ? new AgentTriedCase(AgentTrialOutcome.Ok, Mistake, [])
        : new AgentTriedCase(AgentTrialOutcome.Fail, AgentReasons.StepError, []);
}
