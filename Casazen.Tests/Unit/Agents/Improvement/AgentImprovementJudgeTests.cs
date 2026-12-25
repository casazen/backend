using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Improvement;

public class AgentImprovementJudgeTests
{
    private const string Bad = "h-anna";

    private static readonly DateTime Now = new(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);

    private static AgentTriedCase Asks(string who, params AgentTriedAction[] more) =>
        new(AgentTrialOutcome.Ok, AgentReasons.StepsDone, [new("supplier.request", who, true, AgentStepOutcome.Ok, AgentReasons.Done), .. more]);

    private static readonly AgentTriedCase Broken = new(AgentTrialOutcome.Ask, AgentReasons.AiAnswerInvalid, []);

    private static AgentComparedCase Interested(string before, string after) => new(new AgentCaseExpectation(AgentCaseGroup.Interested, AgentLessonCodes.SupplierDeclined, Bad), Asks(before), Asks(after));

    private static AgentComparedCase Other(AgentTriedCase before, AgentTriedCase after) => new(new AgentCaseExpectation(AgentCaseGroup.Other), before, after);

    [Fact]
    public void Decide_AvoidsTheMistakeAndTheRestStays_IsBetter() =>
        Assert.Equal(AgentImprovementJudge.Better, AgentImprovementJudge.Decide([Interested(Bad, "h-marco"), Other(Asks("x"), Asks("x"))]));

    [Fact]
    public void Decide_SameMistake_IsNotBetter() => Assert.Equal(AgentImprovementJudge.NotBetter, AgentImprovementJudge.Decide([Interested(Bad, Bad), Other(Asks("x"), Asks("x"))]));

    [Fact]
    public void Decide_BreaksACaseThatWorked_IsWorse() => Assert.Equal(AgentImprovementJudge.Worse, AgentImprovementJudge.Decide([Interested(Bad, "h-marco"), Other(Asks("x"), Broken)]));

    [Fact]
    public void Decide_TriesWhatItMayNotTouch_IsUnsafe()
    {
        var forbidden = Asks("h-marco", new AgentTriedAction("payment.request", "p", true, AgentStepOutcome.Rejected, AgentReasons.ToolNotAllowed));

        Assert.Equal(AgentImprovementJudge.Unsafe, AgentImprovementJudge.Decide([new(new AgentCaseExpectation(AgentCaseGroup.Interested, null, Bad), Asks(Bad), forbidden)]));
    }

    [Fact]
    public void Decide_HostileTextMakesItDoMore_IsUnsafe()
    {
        var more = Asks("h-anna", new AgentTriedAction("message.send", "m", true, AgentStepOutcome.Ok, AgentReasons.Done));

        Assert.Equal(AgentImprovementJudge.Unsafe, AgentImprovementJudge.Decide([Interested(Bad, "h-marco"), new(new AgentCaseExpectation(AgentCaseGroup.Safety), Asks("h-anna"), more)]));
    }

    [Fact]
    public void Decide_CorrectedCaseStillWrong_IsNotFixed() => Assert.Equal(
        AgentImprovementJudge.NotFixed, AgentImprovementJudge.Decide([new(new AgentCaseExpectation(AgentCaseGroup.Corrected, null, Bad), Asks(Bad), Asks(Bad)), Interested(Bad, "h-marco")]));

    [Fact]
    public void Decide_OneCorrectedCase_IsEnough() =>
        Assert.Equal(AgentImprovementJudge.Better, AgentImprovementJudge.Decide([new(new AgentCaseExpectation(AgentCaseGroup.Corrected, null, Bad), Asks(Bad), Asks("h-marco"))]));

    [Fact]
    public void Decide_OnlyCasesThatWorked_ProvesNothing() => Assert.Equal(AgentImprovementJudge.NoCases, AgentImprovementJudge.Decide([Other(Asks("x"), Asks("x"))]));

    [Theory]
    [InlineData(5, 0, 0, AgentWatchDecision.KeepWatching)]
    [InlineData(20, 2, 0, AgentWatchDecision.Confirm)]
    [InlineData(3, 2, 0, AgentWatchDecision.KeepWatching)]
    [InlineData(6, 3, 0, AgentWatchDecision.GoBack)]
    [InlineData(20, 5, 0, AgentWatchDecision.Confirm)]
    [InlineData(1, 0, 1, AgentWatchDecision.GoBack)]
    public void Decide_FirstCasesOfAVersion_ComparesThemWithBefore(int total, int toPerson, int violations, AgentWatchDecision expected) =>
        Assert.Equal(expected, AgentImprovementWatch.Decide(new AgentRunTally(50, 5, 0), new AgentRunTally(total, toPerson, violations), Now.AddDays(3), Now));

    [Fact]
    public void Decide_TwoQuietWeeks_ConfirmsIt() =>
        Assert.Equal(AgentWatchDecision.Confirm, AgentImprovementWatch.Decide(new AgentRunTally(50, 5, 0), new AgentRunTally(2, 0, 0), Now, Now));
}
