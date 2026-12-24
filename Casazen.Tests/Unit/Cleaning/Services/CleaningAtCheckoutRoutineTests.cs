using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class CleaningAtCheckoutRoutineTests
{
    private static readonly Guid OrgA = RoutineRig.OrgA;
    private static readonly string CleaningAction = RoutineRig.Actions(("CreateCleaningRequest", "{}"));

    public static TheoryData<CleaningAutomationOutcome, string?, string, string?> Answers => new()
    {
        { CleaningAutomationOutcome.Created, null, RoutineActionOutcomes.Done, null },
        { CleaningAutomationOutcome.AlreadyCreated, null, RoutineActionOutcomes.Done, RoutineCodes.CleaningAlreadyPlanned },
        { CleaningAutomationOutcome.AlreadyPlanned, null, RoutineActionOutcomes.Done, RoutineCodes.CleaningAlreadyPlanned },
        { CleaningAutomationOutcome.NotConfigured, null, RoutineActionOutcomes.Blocked, RoutineCodes.CleaningNotConfigured },
        { CleaningAutomationOutcome.StayNotActive, null, RoutineActionOutcomes.Blocked, RoutineCodes.BookingNotActive },
        { CleaningAutomationOutcome.Failed, ServiceRequestErrorCodes.SupplierInactive, RoutineActionOutcomes.Failed, ServiceRequestErrorCodes.SupplierInactive },
        { CleaningAutomationOutcome.Failed, CleaningAutomationCodes.StayNotFound, RoutineActionOutcomes.Failed, RoutineCodes.CleaningNeedsBooking },
        { CleaningAutomationOutcome.ModuleOff, null, RoutineActionOutcomes.Failed, RoutineCodes.ActionError },
    };

    [Fact]
    public async Task CheckInCompleted_RequestsCheckoutCleaningOnceWithoutRunningOtherEventRoutines()
    {
        var rig = new RoutineRig();
        var booking = await rig.SeedBookingAsync(OrgA);
        var cleaning = new Mock<ICleaningAutomationService>(MockBehavior.Strict);
        cleaning.Setup(c => c.CreateForStayAsync(OrgA, booking.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleaningAutomationResult(CleaningAutomationOutcome.Created, null));
        rig.Cleaning = cleaning.Object;
        await rig.SeedRoutineAsync(OrgA, RoutineEventType.CheckinOccurred, CleaningAction);
        await rig.SeedRoutineAsync(OrgA, RoutineEventType.CheckoutOccurred, RoutineRig.Actions(("NotifyOwner", "{}")));
        var trigger = RoutineEventMap.Of(DomainEventType.CheckInCompleted)!.Value;
        await rig.TriggerAsync(OrgA, trigger, RoutineRig.PayloadOf(booking), "arrival");
        await rig.TriggerAsync(OrgA, trigger, RoutineRig.PayloadOf(booking), "arrival");
        Assert.Equal(RoutineExecutionOutcomes.Success, (await rig.SingleExecutionAsync()).Outcome);
        cleaning.Verify(c => c.CreateForStayAsync(OrgA, booking.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("YES", true, RoutineActionOutcomes.Done, null)]
    [InlineData("Yes.", true, RoutineActionOutcomes.Done, null)]
    [InlineData("Sì", true, RoutineActionOutcomes.Done, null)]
    [InlineData("no", true, RoutineActionOutcomes.Skipped, RoutineCodes.AiConditionFalse)]
    [InlineData("<think>YES was considered</think>\nNO", true, RoutineActionOutcomes.Skipped, RoutineCodes.AiConditionFalse)]
    [InlineData("NO", true, RoutineActionOutcomes.Skipped, RoutineCodes.AiConditionFalse)]
    [InlineData("UNKNOWN", true, RoutineActionOutcomes.Done, RoutineCodes.AiUndecided)]
    [InlineData("", true, RoutineActionOutcomes.Done, RoutineCodes.AiUndecided)]
    [InlineData("YES", false, RoutineActionOutcomes.Done, RoutineCodes.AiUndecided)]
    public async Task AgentStopsACleaningOnlyWithAClearNo_AndAsksAgainWhenItCannotDecide(
        string answer, bool configured, string outcome, string? code)
    {
        var rig = new RoutineRig();
        var booking = await rig.SeedBookingAsync(OrgA);
        var ai = new Mock<IAiProvider>(MockBehavior.Strict);
        ai.Setup(p => p.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Economy, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiGenerationResult(answer, 1, 1, AiModelTier.Economy, false, configured));
        ai.Setup(p => p.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Economy, It.Is<string>(k => k.StartsWith("agent-plan:")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiGenerationResult("[0]", 1, 1, AiModelTier.Economy, false));
        rig.Ai = ai.Object;
        var cleaning = new Mock<ICleaningAutomationService>(MockBehavior.Strict);
        cleaning.Setup(c => c.CreateForStayAsync(OrgA, booking.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleaningAutomationResult(CleaningAutomationOutcome.Created, null));
        rig.Cleaning = cleaning.Object;
        await rig.SeedRoutineAsync(OrgA, RoutineEventType.AfterCheckout,
            RoutineRig.Actions(("CreateCleaningRequest", """{"aiCondition":"Only for stays of at least three nights"}""")));

        await rig.TriggerAsync(OrgA, RoutineEventType.AfterCheckout, RoutineRig.PayloadOf(booking), "checkout");
        await rig.TriggerAsync(OrgA, RoutineEventType.AfterCheckout, RoutineRig.PayloadOf(booking), "checkout");

        var result = Assert.Single(RoutineRig.ResultOf(await rig.SingleExecutionAsync()).Actions);
        Assert.Equal((outcome, code), (result.Outcome, result.Code));
        Assert.Equal(code == RoutineCodes.AiUndecided ? 3 : 2, ai.Invocations.Count);
        Assert.Equal(outcome == RoutineActionOutcomes.Done ? 1 : 0, cleaning.Invocations.Count);
        await using var db = rig.NewDb();
        Assert.Empty(db.InternalActivities);
    }

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task TheAnswerOfTheAutomation_IsTheResultOfTheAction(CleaningAutomationOutcome outcome, string? code, string expectedOutcome, string? expectedCode)
    {
        var rig = new RoutineRig();
        var booking = await rig.SeedBookingAsync(OrgA);
        var cleaning = new Mock<ICleaningAutomationService>(MockBehavior.Strict);
        cleaning
            .Setup(c => c.CreateForStayAsync(OrgA, booking.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleaningAutomationResult(outcome, code));
        rig.Cleaning = cleaning.Object;
        await rig.SeedRoutineAsync(OrgA, RoutineEventType.AfterCheckout, CleaningAction);

        await rig.TriggerAsync(OrgA, RoutineEventType.AfterCheckout, RoutineRig.PayloadOf(booking));

        var execution = await rig.SingleExecutionAsync();
        var action = Assert.Single(RoutineRig.ResultOf(execution).Actions);
        Assert.Equal(new RoutineActionResult(0, RoutineActionType.CreateCleaningRequest, expectedOutcome, expectedCode), action);
        Assert.Equal(expectedOutcome == RoutineActionOutcomes.Failed ? RoutineExecutionOutcomes.Failed : RoutineExecutionOutcomes.Success, execution.Outcome);
        cleaning.Verify(c => c.CreateForStayAsync(OrgA, booking.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TheAutomation_IsAskedInTheOrgOfTheRoutine()
    {
        var rig = new RoutineRig();
        var booking = await rig.SeedBookingAsync(OrgA);
        var cleaning = new Mock<ICleaningAutomationService>(MockBehavior.Strict);
        cleaning
            .Setup(c => c.CreateForStayAsync(RoutineRig.OrgB, booking.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleaningAutomationResult(CleaningAutomationOutcome.Failed, CleaningAutomationCodes.StayNotFound));
        rig.Cleaning = cleaning.Object;
        await rig.SeedRoutineAsync(RoutineRig.OrgB, RoutineEventType.AfterCheckout, CleaningAction);

        await rig.TriggerAsync(RoutineRig.OrgB, RoutineEventType.AfterCheckout, RoutineRig.PayloadOf(booking));

        var action = Assert.Single(RoutineRig.ResultOf(await rig.SingleExecutionAsync()).Actions);
        Assert.Equal((RoutineActionOutcomes.Failed, RoutineCodes.CleaningNeedsBooking), (action.Outcome, action.Code));
    }

    [Fact]
    public async Task AnEventThatNamesNoBooking_FailsTheAction_AndTheAutomationIsNeverAsked()
    {
        var rig = new RoutineRig();
        rig.Cleaning = new Mock<ICleaningAutomationService>(MockBehavior.Strict).Object;
        await rig.SeedRoutineAsync(OrgA, RoutineEventType.AfterCheckout, CleaningAction);

        await rig.TriggerAsync(OrgA, RoutineEventType.AfterCheckout, new { PropertyId = Guid.NewGuid() });

        var action = Assert.Single(RoutineRig.ResultOf(await rig.SingleExecutionAsync()).Actions);
        Assert.Equal((RoutineActionOutcomes.Failed, RoutineCodes.CleaningNeedsBooking), (action.Outcome, action.Code));
    }

    [Fact]
    public async Task TestMode_Simulates_AndAnEngineWithNoAutomation_FailsTheAction()
    {
        var rig = new RoutineRig();
        var booking = await rig.SeedBookingAsync(OrgA);
        var strict = new Mock<ICleaningAutomationService>(MockBehavior.Strict);
        rig.Cleaning = strict.Object;
        await rig.SeedRoutineAsync(OrgA, RoutineEventType.AfterCheckout, CleaningAction, testMode: true);

        await rig.TriggerAsync(OrgA, RoutineEventType.AfterCheckout, RoutineRig.PayloadOf(booking));
        var simulated = Assert.Single(RoutineRig.ResultOf(await rig.SingleExecutionAsync()).Actions);

        var other = new RoutineRig();
        var otherBooking = await other.SeedBookingAsync(OrgA);
        await other.SeedRoutineAsync(OrgA, RoutineEventType.AfterCheckout, CleaningAction);
        await other.TriggerAsync(OrgA, RoutineEventType.AfterCheckout, RoutineRig.PayloadOf(otherBooking));
        var unavailable = Assert.Single(RoutineRig.ResultOf(await other.SingleExecutionAsync()).Actions);

        Assert.Equal(RoutineActionOutcomes.Simulated, simulated.Outcome);
        Assert.Equal((RoutineActionOutcomes.Failed, RoutineCodes.ActionNotAvailable), (unavailable.Outcome, unavailable.Code));
    }

    [Fact]
    public async Task TheReadyRoutine_IsARoutineTheApiSaves_AndItCanBeActivated()
    {
        var rig = new RoutineRig();
        await using var db = rig.NewDb();
        var management = rig.Management(db);

        var created = await management.CreateAsync(
            OrgA,
            new RoutineCommand(
                "Pulizia al check-out",
                nameof(RoutineEventType.AfterCheckout),
                RoutineRig.Json("""{"hours":0}"""),
                null,
                [new RoutineActionInput(nameof(RoutineActionType.CreateCleaningRequest), RoutineRig.Json("{}"))],
                TestMode: false,
                Active: false));
        var active = await management.SetActiveAsync(OrgA, created.Id, active: true);

        Assert.True(active.Active);
        Assert.Equal(RoutineEventType.AfterCheckout, active.EventType);
        Assert.Equal(0, TimeTrigger.OffsetHours(active.EventConfig));
    }

    private static DomainEvent Event(DomainEventType type, Guid orgId, Guid entityId) =>
        new(Guid.NewGuid(), orgId, type, entityId, new DateTime(2026, 10, 9, 10, 0, 0, DateTimeKind.Utc), "{}");

    [Fact]
    public async Task TheDatesOfTheStayChange_TheAutomationFollowsThem()
    {
        var orgId = Guid.NewGuid();
        var bookingId = Guid.NewGuid();
        var cleaning = new Mock<ICleaningAutomationService>(MockBehavior.Strict);
        cleaning
            .Setup(c => c.FollowStayDatesAsync(orgId, bookingId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleaningAutomationResult(CleaningAutomationOutcome.Moved));

        await new CleaningBookingChangesHandler(cleaning.Object, NullLogger<CleaningBookingChangesHandler>.Instance)
            .HandleAsync(Event(DomainEventType.BookingModified, orgId, bookingId), CancellationToken.None);

        cleaning.Verify(c => c.FollowStayDatesAsync(orgId, bookingId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TheBookingIsCancelled_TheAutomationFollowsIt()
    {
        var orgId = Guid.NewGuid();
        var bookingId = Guid.NewGuid();
        var cleaning = new Mock<ICleaningAutomationService>(MockBehavior.Strict);
        cleaning
            .Setup(c => c.FollowStayCancellationAsync(orgId, bookingId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleaningAutomationResult(CleaningAutomationOutcome.Cancelled));

        await new CleaningBookingChangesHandler(cleaning.Object, NullLogger<CleaningBookingChangesHandler>.Instance)
            .HandleAsync(Event(DomainEventType.BookingCancelled, orgId, bookingId), CancellationToken.None);

        cleaning.Verify(c => c.FollowStayCancellationAsync(orgId, bookingId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TheStayIsMarkedAsANoShow_TheAutomationFollowsItLikeACancellation()
    {
        var orgId = Guid.NewGuid();
        var bookingId = Guid.NewGuid();
        var cleaning = new Mock<ICleaningAutomationService>(MockBehavior.Strict);
        cleaning
            .Setup(c => c.FollowStayCancellationAsync(orgId, bookingId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleaningAutomationResult(CleaningAutomationOutcome.Cancelled));

        await new CleaningBookingChangesHandler(cleaning.Object, NullLogger<CleaningBookingChangesHandler>.Instance)
            .HandleAsync(Event(DomainEventType.BookingNoShowMarked, orgId, bookingId), CancellationToken.None);

        cleaning.Verify(c => c.FollowStayCancellationAsync(orgId, bookingId, It.IsAny<CancellationToken>()), Times.Once);
        cleaning.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EveryOtherEvent_AndAnEventWithNoBooking_IsIgnored()
    {
        var strict = new Mock<ICleaningAutomationService>(MockBehavior.Strict);
        var handler = new CleaningBookingChangesHandler(strict.Object, NullLogger<CleaningBookingChangesHandler>.Instance);

        foreach (var type in Enum.GetValues<DomainEventType>().Where(t => t is not (DomainEventType.BookingModified or DomainEventType.LateCheckoutConfirmed or DomainEventType.BookingCancelled or DomainEventType.BookingNoShowMarked)))
            await handler.HandleAsync(Event(type, Guid.NewGuid(), Guid.NewGuid()), CancellationToken.None);

        await handler.HandleAsync(Event(DomainEventType.BookingModified, Guid.NewGuid(), Guid.Empty), CancellationToken.None);
        await handler.HandleAsync(Event(DomainEventType.BookingCancelled, Guid.NewGuid(), Guid.Empty), CancellationToken.None);
        await handler.HandleAsync(Event(DomainEventType.BookingNoShowMarked, Guid.NewGuid(), Guid.Empty), CancellationToken.None);

        strict.VerifyNoOtherCalls();
    }

    private static readonly DateTime CheckOutDay = new(2026, 10, 12, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void StartUtc_IsTheCheckOutDayAtTheTimeOfTheSetup_ThenOfTheProperty_ThenTen()
    {
        var setup = CleaningSchedule.StartUtc(CheckOutDay, new TimeOnly(12, 15), new TimeOnly(11, 0), "Europe/Rome");
        var property = CleaningSchedule.StartUtc(CheckOutDay, null, new TimeOnly(11, 0), "Europe/Rome");
        var fallback = CleaningSchedule.StartUtc(CheckOutDay, null, null, "Europe/Rome");
        var winter = CleaningSchedule.StartUtc(new DateTime(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc), null, null, "Europe/Rome");

        Assert.Equal(new DateTime(2026, 10, 12, 10, 15, 0, DateTimeKind.Utc), setup);
        Assert.Equal(new DateTime(2026, 10, 12, 9, 0, 0, DateTimeKind.Utc), property);
        Assert.Equal(new DateTime(2026, 10, 12, 8, 0, 0, DateTimeKind.Utc), fallback);
        Assert.Equal(new DateTime(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc), winter);
        Assert.All([setup, property, fallback, winter], instant => Assert.Equal(DateTimeKind.Utc, instant.Kind));
    }

    [Fact]
    public void StartUtc_ReadsTheClockOfTheProperty()
    {
        var london = CleaningSchedule.StartUtc(CheckOutDay, null, null, "Europe/London");
        var none = CleaningSchedule.StartUtc(CheckOutDay, null, null, null);
        var unknown = CleaningSchedule.StartUtc(CheckOutDay, null, null, "Mars/Olympus_Mons");

        Assert.Equal(new DateTime(2026, 10, 12, 9, 0, 0, DateTimeKind.Utc), london);
        Assert.Equal(new DateTime(2026, 10, 12, 8, 0, 0, DateTimeKind.Utc), none);
        Assert.Equal(none, unknown);
    }

    [Fact]
    public void Duration_IsTheOneOfTheSetup_OrTwoHours()
    {
        Assert.Equal(90, CleaningSchedule.DurationOf(90));
        Assert.Equal(120, CleaningSchedule.DurationOf(null));
        Assert.Equal(120, CleaningSchedule.DefaultDurationMinutes);
    }

    private static readonly CleaningAutomationTarget Supplier = new(
        PropertyCleanerKind.Supplier, "Pulizie Srl", true, new DateTime(2026, 11, 23, 9, 0, 0, DateTimeKind.Utc), "Europe/Rome", 120, 7500, "EUR", SupplierMustAccept: true, BackupSuppliers: false);

    public static TheoryData<CleaningAutomationOutcome, string?, bool, string?> Previews => new()
    {
        { CleaningAutomationOutcome.Created, null, false, null },
        { CleaningAutomationOutcome.AlreadyPlanned, null, false, RoutineCodes.CleaningAlreadyPlanned },
        { CleaningAutomationOutcome.NotConfigured, null, true, RoutineCodes.CleaningNotConfigured },
        { CleaningAutomationOutcome.StayNotActive, null, true, RoutineCodes.BookingNotActive },
        { CleaningAutomationOutcome.Failed, CleaningAutomationCodes.SupplierCurrencyMismatch, true, CleaningAutomationCodes.SupplierCurrencyMismatch },
        { CleaningAutomationOutcome.Failed, ServiceRequestErrorCodes.SupplierInactive, true, ServiceRequestErrorCodes.SupplierInactive },
    };

    [Theory]
    [MemberData(nameof(Previews))]
    public async Task Simulate_AsksTheAutomationWhatTheRunWouldDo(CleaningAutomationOutcome outcome, string? code, bool blocks, string? expectedCode)
    {
        var rig = new RoutineRig();
        var booking = await rig.SeedBookingAsync(OrgA);
        var target = outcome == CleaningAutomationOutcome.Created ? Supplier : null;
        var cleaning = new Mock<ICleaningAutomationService>(MockBehavior.Strict);
        cleaning
            .Setup(c => c.PreviewForStayAsync(OrgA, booking.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleaningAutomationPreview(outcome, code, target));
        rig.Cleaning = cleaning.Object;
        var routine = await rig.SeedRoutineAsync(OrgA, RoutineEventType.CheckoutOccurred, CleaningAction);

        await using var db = rig.NewDb();
        var result = await rig.Service(db).SimulateAsync(OrgA, routine.Id, new { bookingId = booking.Id });

        Assert.True(result.WouldExecute);
        var action = Assert.Single(result.Actions);
        Assert.Equal((blocks, expectedCode, target), (action.WouldBlock, action.Code, action.Cleaning));
        cleaning.Verify(c => c.PreviewForStayAsync(OrgA, booking.Id, It.IsAny<CancellationToken>()), Times.Once);
        cleaning.VerifyNoOtherCalls();
        Assert.Empty(await rig.ExecutionsAsync());
    }

    [Fact]
    public async Task Simulate_OfARoutineInTestModeOrSwitchedOff_SaysSo()
    {
        var rig = new RoutineRig();
        var booking = await rig.SeedBookingAsync(OrgA);
        var cleaning = new Mock<ICleaningAutomationService>();
        cleaning
            .Setup(c => c.PreviewForStayAsync(OrgA, booking.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleaningAutomationPreview(CleaningAutomationOutcome.Created, null, Supplier));
        rig.Cleaning = cleaning.Object;
        var testing = await rig.SeedRoutineAsync(OrgA, RoutineEventType.CheckoutOccurred, CleaningAction, testMode: true);
        var off = await rig.SeedRoutineAsync(OrgA, RoutineEventType.CheckoutOccurred, CleaningAction, active: false);

        await using var db = rig.NewDb();
        var inTest = await rig.Service(db).SimulateAsync(OrgA, testing.Id, new { bookingId = booking.Id });
        var inactive = await rig.Service(db).SimulateAsync(OrgA, off.Id, new { bookingId = booking.Id });

        Assert.Equal((true, true), (inTest.TestMode, inTest.Active));
        Assert.Equal((false, false), (inactive.TestMode, inactive.Active));
    }

    [Fact]
    public async Task WithoutTheAiModule_TheSimulationSaysTheRoutineWouldNotRun_AndAnEventRecordsWhy()
    {
        var rig = new RoutineRig();
        var booking = await rig.SeedBookingAsync(OrgA);
        var cleaning = new Mock<ICleaningAutomationService>(MockBehavior.Strict);
        cleaning
            .Setup(c => c.PreviewForStayAsync(OrgA, booking.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CleaningAutomationPreview(CleaningAutomationOutcome.Created, null, Supplier));
        rig.Cleaning = cleaning.Object;
        var routine = await rig.SeedRoutineAsync(OrgA, RoutineEventType.CheckoutOccurred, CleaningAction);
        await RemoveTheAiModuleAsync(rig, OrgA);

        await using (var db = rig.NewDb())
        {
            var result = await rig.Service(db).SimulateAsync(OrgA, routine.Id, new { bookingId = booking.Id });
            Assert.Equal((true, false, RoutineCodes.AiSubscriptionRequired), (result.ConditionsMatched, result.WouldExecute, result.Code));
        }

        await rig.TriggerAsync(OrgA, RoutineEventType.CheckoutOccurred, RoutineRig.PayloadOf(booking), "checkout");
        await rig.TriggerAsync(OrgA, RoutineEventType.CheckoutOccurred, RoutineRig.PayloadOf(booking), "checkout");

        var execution = await rig.SingleExecutionAsync();
        Assert.Equal(RoutineExecutionOutcomes.Failed, execution.Outcome);
        Assert.Equal(RoutineCodes.AiSubscriptionRequired, RoutineRig.ResultOf(execution).Code);
        Assert.Empty(RoutineRig.ResultOf(execution).Actions);
        cleaning.Verify(c => c.CreateForStayAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WithoutTheAiModule_ARoutineWhoseConditionIsNotMet_RecordsNothing()
    {
        var rig = new RoutineRig();
        var booking = await rig.SeedBookingAsync(OrgA, BookingSource.Direct);
        rig.Cleaning = new Mock<ICleaningAutomationService>(MockBehavior.Strict).Object;
        await rig.SeedRoutineAsync(
            OrgA,
            RoutineEventType.CheckoutOccurred,
            CleaningAction,
            """{"version":"1.0","groups":[{"operator":"AND","rules":[{"fieldId":"channel","operator":"equals","value":"Airbnb"}]}]}""");
        await RemoveTheAiModuleAsync(rig, OrgA);

        await rig.TriggerAsync(OrgA, RoutineEventType.CheckoutOccurred, RoutineRig.PayloadOf(booking));

        Assert.Empty(await rig.ExecutionsAsync());
    }

    private static async Task RemoveTheAiModuleAsync(RoutineRig rig, Guid orgId)
    {
        await using var db = rig.NewDb();
        var org = await db.Orgs.SingleAsync(o => o.Id == orgId);
        org.CommercialSignupJson = new CommercialSignup { PlanTier = "Pro", Addons = [] }.Serialize();
        org.SubscriptionStatus = SubscriptionStatus.Active;
        org.CommercialPaymentConfirmed = true;
        org.CommercialPaidAddonsJson = "[]";
        await db.SaveChangesAsync();
    }
}
