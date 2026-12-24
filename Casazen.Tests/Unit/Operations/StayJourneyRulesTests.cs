using Casazen.Core.Operations.Services;
using Xunit;

namespace Casazen.Tests.Unit.Operations;

public class StayJourneyRulesTests
{
    private static readonly DateTime Arrival = new(2026, 12, 20, 14, 0, 0, DateTimeKind.Utc);

    private static StayJourneyFacts Facts(
        StayCheckInFact checkIn = StayCheckInFact.Sent,
        StayIdentityFact identity = StayIdentityFact.NotStarted,
        bool identityRequired = true,
        StayAlloggiatiFact alloggiati = StayAlloggiatiFact.Scheduled,
        bool swiss = false,
        decimal due = 500m,
        decimal paid = 0m,
        bool channelCollects = false,
        bool accessCode = true,
        bool released = false,
        bool arrived = false,
        bool cleaning = true,
        StayCleaningFact cleaningFact = StayCleaningFact.None,
        bool cleaningByRoutine = false,
        bool linkScheduled = false) =>
        new(Guid.NewGuid(), Arrival, Arrival.AddDays(3).AddHours(-4), swiss, due, paid, channelCollects, "EUR", checkIn, 3, 1, identityRequired, identity,
            alloggiati, accessCode, released, arrived, false, cleaning, cleaningFact, "18:30", cleaningByRoutine, linkScheduled);

    [Fact]
    public void Compute_KeepsTheOrderOfTheSteps()
    {
        var journey = StayJourneyRules.Compute(Facts(), StayJourneyPolicy.Default, Arrival.AddDays(-10));

        Assert.Equal(StayStepKeys.Ordered, journey.Steps.Select(s => s.Key));
    }

    [Fact]
    public void Compute_FarFromArrival_IsNotBlocked_AndTheGuestHasTheCheckIn()
    {
        var journey = StayJourneyRules.Compute(Facts(), StayJourneyPolicy.Default, Arrival.AddDays(-10));

        Assert.False(journey.ArrivalBlocked);
        var checkIn = journey.Step(StayStepKeys.CheckIn)!;
        Assert.Equal(StayStepState.GuestTurn, checkIn.State);
        Assert.Equal(Arrival.AddHours(-48), checkIn.DueAt);
        Assert.Equal([1, 3], checkIn.Text.Args.Cast<int>());
        Assert.Equal(StayStepState.Waiting, journey.Step(StayStepKeys.Identity)!.State);
        Assert.Equal(StayStepState.Waiting, journey.Step(StayStepKeys.AccessCode)!.State);
    }

    [Theory]
    [InlineData(24, 30, false)]
    [InlineData(48, 30, true)]
    [InlineData(72, 71, true)]
    public void Compute_InsideTheThreshold_BlocksTheArrival(int threshold, int hoursBefore, bool blocked)
    {
        var policy = new StayJourneyPolicy(threshold, new HashSet<string>());

        var journey = StayJourneyRules.Compute(Facts(), policy, Arrival.AddHours(-hoursBefore));

        Assert.Equal(blocked, journey.ArrivalBlocked);
        Assert.Equal(blocked ? StayStepKeys.CheckIn : null, journey.BlockedReason);
        Assert.Equal(blocked ? StayStepState.Blocked : StayStepState.GuestTurn, journey.Step(StayStepKeys.CheckIn)!.State);
    }

    [Fact]
    public void Compute_CheckInDoneAndIdentityToVerify_BlocksOnIdentity_AndItIsTheHostsTurn()
    {
        var journey = StayJourneyRules.Compute(
            Facts(StayCheckInFact.Completed, StayIdentityFact.AwaitingOperator), StayJourneyPolicy.Default, Arrival.AddHours(-10));

        Assert.True(journey.ArrivalBlocked);
        Assert.Equal(StayStepKeys.Identity, journey.BlockedReason);
        var identity = journey.Step(StayStepKeys.Identity)!;
        Assert.Equal(StayStepState.Blocked, identity.State);
        Assert.Equal(StayActor.Host, identity.Actor);
        Assert.Equal(StayStepKeys.Identity, identity.Task);
        Assert.NotNull(journey.NextAction);
        Assert.True(journey.PendingDecisions >= 1);
    }

    [Fact]
    public void Compute_EverythingDone_IsNotBlocked_AndTheCodeIsScheduled()
    {
        var journey = StayJourneyRules.Compute(
            Facts(StayCheckInFact.Completed, StayIdentityFact.Approved, paid: 500m), StayJourneyPolicy.Default, Arrival.AddHours(-5));

        Assert.False(journey.ArrivalBlocked);
        Assert.Equal(StayStepState.Done, journey.Step(StayStepKeys.Payment)!.State);
        Assert.Equal(StayStepState.Scheduled, journey.Step(StayStepKeys.AccessCode)!.State);
    }

    [Fact]
    public void Compute_ManualIdentityAfterCheckIn_IsVisibleWithoutBlockingArrivalOrAccess()
    {
        var facts = Facts(StayCheckInFact.Completed, identityRequired: false, paid: 500m, cleaning: false) with { IdentityAvailable = true };
        var journey = StayJourneyRules.Compute(facts, StayJourneyPolicy.Default, Arrival.AddHours(-5));

        Assert.Equal(StayStepState.Done, journey.Step(StayStepKeys.CheckIn)!.State);
        Assert.Equal(StayStepState.Waiting, journey.Step(StayStepKeys.Identity)!.State);
        Assert.False(journey.ArrivalBlocked);
        Assert.Equal(StayStepState.Scheduled, journey.Step(StayStepKeys.AccessCode)!.State);
        Assert.Null(journey.NextAction);
    }

    [Fact]
    public void Compute_WithoutIdentity_LeavesTheStepOut_AndOnlyTheCheckInBlocks()
    {
        var journey = StayJourneyRules.Compute(Facts(identityRequired: false), StayJourneyPolicy.Default, Arrival.AddHours(-5));

        Assert.Null(journey.Step(StayStepKeys.Identity));
        Assert.Equal(StayStepKeys.CheckIn, journey.BlockedReason);
        Assert.Equal(StayStepState.Scheduled, journey.Step(StayStepKeys.AccessCode)!.State);
    }

    [Fact]
    public void Compute_DisabledOptionalSteps_AreLeftOut()
    {
        var policy = new StayJourneyPolicy(48, new HashSet<string> { StayStepKeys.Cleaning, StayStepKeys.Payment });

        var journey = StayJourneyRules.Compute(Facts(), policy, Arrival.AddDays(-10));

        Assert.DoesNotContain(journey.Steps, s => s.Key is StayStepKeys.Cleaning or StayStepKeys.Payment);
    }

    [Fact]
    public void Compute_PaymentCollectedByTheChannel_IsDoneBySystem()
    {
        var step = StayJourneyRules.Compute(Facts(channelCollects: true), StayJourneyPolicy.Default, Arrival.AddDays(-10)).Step(StayStepKeys.Payment)!;

        Assert.Equal(StayStepState.Done, step.State);
        Assert.Equal("payment_by_channel", step.Text.Code);
    }

    [Fact]
    public void Compute_BalanceDue_IsTheHostsTurnWithTheAmount()
    {
        var step = StayJourneyRules.Compute(Facts(due: 840m, paid: 200m), StayJourneyPolicy.Default, Arrival.AddDays(-10)).Step(StayStepKeys.Payment)!;

        Assert.Equal(StayStepState.YourTurn, step.State);
        Assert.Equal(640m, step.Text.Args[0]);
        Assert.Equal(StayStepKeys.Payment, step.Task);
    }

    [Fact]
    public void Compute_InSwitzerland_UsesTheCantonTexts()
    {
        var journey = StayJourneyRules.Compute(Facts(swiss: true, alloggiati: StayAlloggiatiFact.ToSend), StayJourneyPolicy.Default, Arrival);

        Assert.True(journey.InSwitzerland);
        Assert.Equal("canton_to_send", journey.Step(StayStepKeys.Alloggiati)!.Text.Code);
    }

    [Fact]
    public void Compute_WithoutModules_LeavesOutCodeAndCleaning()
    {
        var journey = StayJourneyRules.Compute(Facts(accessCode: false, cleaning: false), StayJourneyPolicy.Default, Arrival.AddDays(-10));

        Assert.DoesNotContain(journey.Steps, s => s.Key is StayStepKeys.AccessCode or StayStepKeys.Cleaning);
    }

    [Fact]
    public void Compute_AfterArrival_IsNeverBlocked()
    {
        var journey = StayJourneyRules.Compute(Facts(arrived: true), StayJourneyPolicy.Default, Arrival.AddHours(2));

        Assert.False(journey.ArrivalBlocked);
        Assert.Equal(StayStepState.Done, journey.Step(StayStepKeys.Arrival)!.State);
    }

    [Fact]
    public void Compute_CleaningARoutineWillCreate_IsScheduledBySystem_AndNoTask()
    {
        var journey = StayJourneyRules.Compute(Facts(cleaningByRoutine: true), StayJourneyPolicy.Default, Arrival.AddDays(-2));

        var cleaning = journey.Step(StayStepKeys.Cleaning)!;
        Assert.Equal(StayStepState.Scheduled, cleaning.State);
        Assert.Equal(StayActor.System, cleaning.Actor);
        Assert.Equal("cleaning_routine", cleaning.Text.Code);
        Assert.Null(cleaning.Task);
    }

    [Fact]
    public void Compute_CleaningOnTheCalendarWithoutAPerson_WaitsForTheRoutine()
    {
        var journey = StayJourneyRules.Compute(
            Facts(cleaningFact: StayCleaningFact.Unassigned, cleaningByRoutine: true), StayJourneyPolicy.Default, Arrival.AddDays(-2));

        Assert.Equal("cleaning_routine", journey.Step(StayStepKeys.Cleaning)!.Text.Code);
    }

    [Theory]
    [InlineData(StayCleaningFact.None, false, "cleaning_to_schedule")]
    [InlineData(StayCleaningFact.Unassigned, false, "cleaning_unassigned")]
    public void Compute_CleaningTheHostMustHandle_StaysTheHostsTurn(StayCleaningFact fact, bool byRoutine, string code)
    {
        var journey = StayJourneyRules.Compute(Facts(cleaningFact: fact, cleaningByRoutine: byRoutine), StayJourneyPolicy.Default, Arrival.AddDays(-2));

        var cleaning = journey.Step(StayStepKeys.Cleaning)!;
        Assert.Equal(StayStepState.YourTurn, cleaning.State);
        Assert.Equal(StayActor.Host, cleaning.Actor);
        Assert.Equal(code, cleaning.Text.Code);
        Assert.Equal(StayStepKeys.Cleaning, cleaning.Task);
    }

    [Fact]
    public void Compute_CheckInLinkTheSystemWillSend_IsScheduled_AndNotTheHostsTurn()
    {
        var journey = StayJourneyRules.Compute(Facts(checkIn: StayCheckInFact.NotSent, linkScheduled: true), StayJourneyPolicy.Default, Arrival.AddDays(-10));

        var checkIn = journey.Step(StayStepKeys.CheckIn)!;
        Assert.Equal(StayStepState.Scheduled, checkIn.State);
        Assert.Equal(StayActor.System, checkIn.Actor);
        Assert.Equal("checkin_link_scheduled", checkIn.Text.Code);
        Assert.Null(checkIn.Task);
    }

    [Theory]
    [InlineData(StayCheckInFact.NotSent, true, 30)]
    [InlineData(StayCheckInFact.NotSent, false, 240)]
    [InlineData(StayCheckInFact.Expired, true, 240)]
    public void Compute_CheckInToSendOrToChase_StaysWithTheHost(StayCheckInFact fact, bool linkScheduled, int hoursBefore)
    {
        var journey = StayJourneyRules.Compute(Facts(checkIn: fact, linkScheduled: linkScheduled), StayJourneyPolicy.Default, Arrival.AddHours(-hoursBefore));

        var checkIn = journey.Step(StayStepKeys.CheckIn)!;
        Assert.Equal(StayActor.Host, checkIn.Actor);
        Assert.Equal(StayStepKeys.CheckIn, checkIn.Task);
        Assert.Equal(hoursBefore <= 48, journey.ArrivalBlocked);
    }

    [Fact]
    public void Compute_CleaningSentToTheSupplier_WaitsForTheSupplier_AndNoTask()
    {
        var journey = StayJourneyRules.Compute(Facts(cleaningFact: StayCleaningFact.Requested), StayJourneyPolicy.Default, Arrival.AddDays(-2));

        var cleaning = journey.Step(StayStepKeys.Cleaning)!;
        Assert.Equal((StayStepState.InProgress, StayActor.Supplier, "cleaning_requested"), (cleaning.State, cleaning.Actor, cleaning.Text.Code));
        Assert.Null(cleaning.Task);
    }
}
