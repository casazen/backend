using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class RoutineAgentTests
{
    private static readonly Guid OrgId = RoutineRig.OrgA;
    private const RoutineEventType Trigger = RoutineEventType.BookingConfirmed;

    [Theory]
    [InlineData("[0]", true, RoutineActionOutcomes.Done, null)]
    [InlineData("<think>Compare the configured actions</think>\n```json\n[0]\n```", true, RoutineActionOutcomes.Done, null)]
    [InlineData("<think>[0]", true, null, RoutineCodes.AiPlanInvalid)]
    [InlineData("Selected [0]", true, RoutineActionOutcomes.Done, null)]
    [InlineData("Seleziono l'operazione [0] perché il check-in è avvenuto.", true, RoutineActionOutcomes.Done, null)]
    [InlineData("[]", true, RoutineActionOutcomes.Skipped, null)]
    [InlineData("NO", true, RoutineActionOutcomes.Skipped, null)]
    [InlineData("[0,0]", true, RoutineActionOutcomes.Done, null)]
    [InlineData("[1]", true, null, RoutineCodes.AiPlanInvalid)]
    [InlineData("{}", true, null, RoutineCodes.AiPlanInvalid)]
    [InlineData("I would contact the housekeeper", true, null, RoutineCodes.AiPlanInvalid)]
    [InlineData("UNKNOWN", true, null, RoutineCodes.AiFactsMissing)]
    [InlineData("Unknown.", true, null, RoutineCodes.AiFactsMissing)]
    [InlineData("[0]", false, null, RoutineCodes.AiUnavailable)]
    public async Task CustomAgentDispatchesOnlyAnAuthorizedPlan(string response, bool configured, string? outcome, string? error)
    {
        var rig = new RoutineRig();
        var stay = await rig.SeedBookingAsync(OrgId, guests: 3);
        var routine = await rig.SeedRoutineAsync(OrgId, Trigger, RoutineRig.Actions(("CreateActivity", """{"text":"check"}""")));
        await using var db = rig.NewDb();
        var objective = "Only for three guests";
        await rig.Management(db).UpdateAsync(OrgId, routine.Id, new RoutineCommand(null, null, null, null, null, null, null, objective));
        var ai = new Mock<IAiProvider>(MockBehavior.Strict);
        ai.Setup(p => p.GenerateAsync(It.Is<AiRequest>(r => r.Prompt.Contains(objective) && r.Prompt.Contains("CreateActivity") && !r.Prompt.Contains(stay.Id.ToString())),
            AiModelTier.Economy, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiGenerationResult(response, 1, 1, AiModelTier.Economy, false, configured));
        rig.Ai = ai.Object;

        await rig.TriggerAsync(OrgId, Trigger, RoutineRig.PayloadOf(stay), "same-event");
        await rig.TriggerAsync(OrgId, Trigger, RoutineRig.PayloadOf(stay), "same-event");
        var result = RoutineRig.ResultOf(await rig.SingleExecutionAsync());
        Assert.Equal(error, result.Code);
        Assert.Equal(outcome, result.Actions.SingleOrDefault()?.Outcome);
        Assert.Equal(outcome == RoutineActionOutcomes.Done ? 1 : 0, await db.InternalActivities.CountAsync());
        Assert.Equal(error is null ? 1 : 2, ai.Invocations.Count);
    }

    [Theory]
    [InlineData("I would contact the housekeeper", RoutineActionOutcomes.Done, RoutineCodes.AiUndecided)]
    [InlineData("UNKNOWN", RoutineActionOutcomes.Done, RoutineCodes.AiUndecided)]
    [InlineData("", RoutineActionOutcomes.Done, RoutineCodes.AiUndecided)]
    [InlineData("[]", RoutineActionOutcomes.Skipped, RoutineCodes.AiNotSelected)]
    [InlineData("[0]", RoutineActionOutcomes.Done, null)]
    public async Task ACleaningIsNotLostWhenTheAgentCannotDecide(string response, string outcome, string? code)
    {
        var (rig, cleaning) = await CleaningRigAsync(response, "Request the cleaning of the end of the stay", ("CreateCleaningRequest", "{}"));

        var execution = await rig.SingleExecutionAsync();
        var action = Assert.Single(RoutineRig.ResultOf(execution).Actions);
        Assert.Equal((outcome, code), (action.Outcome, action.Code));
        Assert.Equal(RoutineExecutionOutcomes.Success, execution.Outcome);
        Assert.Equal(outcome == RoutineActionOutcomes.Done ? 1 : 0, cleaning.Invocations.Count);
    }

    [Fact]
    public async Task ACleaningLeftOutOnce_IsAskedAgain()
    {
        var rig = new RoutineRig();
        var stay = await rig.SeedBookingAsync(OrgId);
        var routine = await rig.SeedRoutineAsync(OrgId, Trigger, RoutineRig.Actions(("CreateCleaningRequest", "{}")));
        await using (var db = rig.NewDb())
        {
            (await db.Routines.SingleAsync(r => r.Id == routine.Id)).AgentObjective = "Always include the cleaning of the stay";
            await db.SaveChangesAsync();
        }

        var ai = new Mock<IAiProvider>(MockBehavior.Strict);
        ai.SetupSequence(p => p.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Economy, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiGenerationResult("[]", 1, 1, AiModelTier.Economy, false))
            .ReturnsAsync(new AiGenerationResult("[0]", 1, 1, AiModelTier.Economy, false));
        rig.Ai = ai.Object;
        var cleaning = new Mock<ICleaningAutomationService>(MockBehavior.Strict);
        cleaning.Setup(c => c.CreateForStayAsync(OrgId, stay.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleaningAutomationResult(CleaningAutomationOutcome.Created, null));
        rig.Cleaning = cleaning.Object;

        await rig.TriggerAsync(OrgId, Trigger, RoutineRig.PayloadOf(stay));

        var action = Assert.Single(RoutineRig.ResultOf(await rig.SingleExecutionAsync()).Actions);
        Assert.Equal((RoutineActionOutcomes.Done, (string?)null), (action.Outcome, action.Code));
        Assert.Equal(2, ai.Invocations.Select(i => i.Arguments[2]).Distinct().Count());
    }

    [Fact]
    public async Task WithoutAnObjective_TheAgentCannotLeaveOutTheCleaning()
    {
        var (rig, cleaning) = await CleaningRigAsync("[]", null, ("CreateCleaningRequest", "{}"));

        Assert.Equal(RoutineActionOutcomes.Done, Assert.Single(RoutineRig.ResultOf(await rig.SingleExecutionAsync()).Actions).Outcome);
        Assert.Single(cleaning.Invocations);
    }

    [Fact]
    public async Task AnUndecidedAgent_RunsTheCleaningOnly_AndTheRoutineIsRecordedAsFailed()
    {
        var (rig, cleaning) = await CleaningRigAsync("UNKNOWN", "Follow the stay", ("CreateActivity", """{"text":"check"}"""), ("CreateCleaningRequest", "{}"));

        var execution = await rig.SingleExecutionAsync();
        Assert.Equal(RoutineExecutionOutcomes.Failed, execution.Outcome);
        Assert.Equal(
            [(RoutineActionOutcomes.Failed, RoutineCodes.AiFactsMissing), (RoutineActionOutcomes.Done, RoutineCodes.AiUndecided)],
            RoutineRig.ResultOf(execution).Actions.Select(a => (a.Outcome, a.Code)));
        Assert.Single(cleaning.Invocations);
        await using var db = rig.NewDb();
        Assert.Empty(db.InternalActivities);
    }

    [Fact]
    public async Task ASecondAnswerIsUsedWhenTheFirstCannotBeRead()
    {
        var rig = new RoutineRig();
        var stay = await rig.SeedBookingAsync(OrgId);
        await rig.SeedRoutineAsync(OrgId, Trigger, RoutineRig.Actions(("CreateActivity", """{"text":"check"}""")));
        var ai = new Mock<IAiProvider>(MockBehavior.Strict);
        ai.SetupSequence(p => p.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Economy, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("timeout"))
            .ReturnsAsync(new AiGenerationResult("[0]", 1, 1, AiModelTier.Economy, false));
        rig.Ai = ai.Object;

        await rig.TriggerAsync(OrgId, Trigger, RoutineRig.PayloadOf(stay));

        Assert.Equal(RoutineExecutionOutcomes.Success, (await rig.SingleExecutionAsync()).Outcome);
        await using var db = rig.NewDb();
        Assert.Single(db.InternalActivities);
    }

    private static async Task<(RoutineRig Rig, Mock<ICleaningAutomationService> Cleaning)> CleaningRigAsync(
        string response, string? objective, params (string Type, string Config)[] actions)
    {
        var rig = new RoutineRig();
        var stay = await rig.SeedBookingAsync(OrgId);
        var routine = await rig.SeedRoutineAsync(OrgId, Trigger, RoutineRig.Actions(actions));
        await using (var db = rig.NewDb())
        {
            (await db.Routines.SingleAsync(r => r.Id == routine.Id)).AgentObjective = objective;
            await db.SaveChangesAsync();
        }

        var ai = new Mock<IAiProvider>();
        ai.Setup(p => p.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Economy, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiGenerationResult(response, 1, 1, AiModelTier.Economy, false));
        rig.Ai = ai.Object;
        var cleaning = new Mock<ICleaningAutomationService>(MockBehavior.Strict);
        cleaning.Setup(c => c.CreateForStayAsync(OrgId, stay.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleaningAutomationResult(CleaningAutomationOutcome.Created, null));
        rig.Cleaning = cleaning.Object;
        await rig.TriggerAsync(OrgId, Trigger, RoutineRig.PayloadOf(stay));
        return (rig, cleaning);
    }

    [Fact]
    public async Task ModuleRemovalStopsAWaitingAgent_AndANewEventIsRecordedAsFailed()
    {
        var rig = new RoutineRig();
        var stay = await rig.SeedBookingAsync(OrgId);
        await rig.SeedRoutineAsync(OrgId, Trigger, RoutineRig.Actions(("Wait", """{"hours":1}"""), ("CreateActivity", """{"text":"check"}""")));
        await using var db = rig.NewDb();
        var org = await db.Orgs.SingleAsync();
        org.CommercialSignupJson = new CommercialSignup { PlanTier = "Pro", Addons = ["ai"] }.Serialize();
        org.SubscriptionStatus = SubscriptionStatus.Active;
        org.CommercialPaymentConfirmed = true;
        org.CommercialPaidAddonsJson = """["ai"]""";
        await db.SaveChangesAsync();
        await rig.TriggerAsync(OrgId, Trigger, RoutineRig.PayloadOf(stay));
        var execution = await rig.SingleExecutionAsync();
        Assert.Equal(RoutineExecutionOutcomes.Waiting, execution.Outcome);
        org.CommercialPaidAddonsJson = "[]";
        await db.SaveChangesAsync();
        await rig.TriggerAsync(OrgId, Trigger, RoutineRig.PayloadOf(stay));
        await rig.ResumeAsync(execution.Id, new FixedTimeProvider(RoutineRig.Now.AddHours(1)));
        var executions = await rig.ExecutionsAsync();
        Assert.Equal(2, executions.Count);
        Assert.All(executions, e =>
        {
            Assert.Equal(RoutineExecutionOutcomes.Failed, e.Outcome);
            Assert.Equal(RoutineCodes.AiSubscriptionRequired, RoutineRig.ResultOf(e).Code);
        });
        Assert.Empty(RoutineRig.ResultOf(executions.Single(e => e.Id != execution.Id)).Actions);
        Assert.Empty(db.InternalActivities);
    }
}
