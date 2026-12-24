using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Operations.Contracts;
using Casazen.Core.Operations.Services;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Cleaning.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Operations.Services;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Integration.Operations;

public class StayJourneyAutomationPostgresTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 9, 20, 8, 0, 0, TimeSpan.Zero);

    private PostgresTestDatabase? _database;
    private HostScopeWorld _world = null!;
    private Guid _bookingId;

    public async Task InitializeAsync()
    {
        _database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = _database.CreateContext();
        _world = await HostScopeScenario.SeedAsync(db);
        CommercialTestWorkspace.Activate(await db.Orgs.SingleAsync(o => o.Id == _world.OrgId), CommercialAddon.Ai, "operations", "identification");
        _bookingId = (await db.Bookings.AsNoTracking().SingleAsync(b => b.PropertyId == _world.Granted.Id && b.Status == BookingStatus.Confirmed)).Id;
        await db.ServiceRequests.Where(r => r.BookingId == _bookingId).ExecuteDeleteAsync();
        db.PropertyCleaningSetups.Add(new PropertyCleaningSetup
        {
            OrgId = _world.OrgId,
            PropertyId = _world.Granted.Id,
            CleanerKind = PropertyCleanerKind.Supplier,
            SupplierOrgId = _world.SupplierOrgId,
            PriceCents = 7500,
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    [PostgresFact]
    public async Task Identity_WithIdentificationAndNoBiometrics_IsVisibleAlongsideCheckIn()
    {
        await using var db = _database!.CreateContext();
        var entry = await Service(db, Now, true).GetAsync(_world.OrgId, _bookingId);

        Assert.NotNull(entry!.Journey.Step(StayStepKeys.CheckIn));
        Assert.Equal(StayStepState.Waiting, entry.Journey.Step(StayStepKeys.Identity)!.State);
    }

    [PostgresFact]
    public async Task Cleaning_ARoutineWillCreate_IsNotATaskOfTheHost()
    {
        await AddRoutineAsync(RoutineEventType.AfterCheckout);

        var cleaning = await CleaningStepAsync(Now);

        Assert.Equal((StayStepState.Scheduled, StayActor.System, "cleaning_routine"), (cleaning.State, cleaning.Actor, cleaning.Text.Code));
        Assert.DoesNotContain(await TasksAsync(), t => t.Type == StayTaskTypes.Cleaning && t.Booking.BookingId == _bookingId);
    }

    [PostgresFact]
    public async Task Cleaning_TheRoutineHasPassedWithoutACleaning_IsTheHostsAgain()
    {
        await AddRoutineAsync(RoutineEventType.BeforeCheckout, eventConfig: """{"days":5}""");

        var cleaning = await CleaningStepAsync(new DateTimeOffset(2026, 10, 10, 8, 0, 0, TimeSpan.Zero));

        Assert.Equal((StayStepState.YourTurn, "cleaning_to_schedule"), (cleaning.State, cleaning.Text.Code));
    }

    [PostgresFact]
    public async Task Cleaning_TheRoutineMissedTheStay_GoesToTheUsualCleaner()
    {
        await AddRoutineAsync(RoutineEventType.BeforeCheckout, eventConfig: """{"days":5}""");
        await using var db = _database!.CreateContext();
        var departure = await db.Bookings.Where(b => b.Id == _bookingId).Select(b => b.CheckOutDate).SingleAsync();
        var clock = new FakeTimeProvider(new DateTimeOffset(DateTime.SpecifyKind(departure, DateTimeKind.Utc)).AddDays(-2));
        var usual = new UsualCleaningPlanner(
            db, new TestFeatureFlags(FeatureFlags.Routines, FeatureFlags.HostTaskAutomation), clock, new ConditionEvaluator(NullLogger<ConditionEvaluator>.Instance));

        Assert.Contains(new UsualCleaningStay(_world.OrgId, _bookingId), await usual.DueAsync(default));
        Assert.Contains(_bookingId, await usual.CoveredAsync(_world.OrgId, [_bookingId], default));
    }

    [PostgresFact]
    public async Task Cleaning_ARoutineInTestModeOrForAnotherProperty_LeavesItToTheHost()
    {
        await AddRoutineAsync(RoutineEventType.AfterCheckout, testMode: true);
        await AddRoutineAsync(RoutineEventType.AfterCheckout,
            condition: $$"""{"version":"1.0","groups":[{"operator":"AND","rules":[{"fieldId":"propertyId","operator":"equals","value":"{{_world.Hidden.Id}}"}]}]}""");

        var cleaning = await CleaningStepAsync(Now);

        Assert.Equal(StayStepState.YourTurn, cleaning.State);
        Assert.Contains(await TasksAsync(), t => t.Type == StayTaskTypes.Cleaning && t.Booking.BookingId == _bookingId);
    }

    [PostgresFact]
    public async Task Cleaning_WithoutTheRoutinesModule_IsTheHosts()
    {
        await AddRoutineAsync(RoutineEventType.AfterCheckout);

        var cleaning = await CleaningStepAsync(Now, routines: false);

        Assert.Equal(StayStepState.YourTurn, cleaning.State);
    }

    [PostgresFact]
    public async Task Cleaning_UnassignedOnTheCalendar_IsLeftToTheRoutine()
    {
        await AddCalendarCleaningAsync();
        var alone = await CleaningStepAsync(Now);
        await AddRoutineAsync(RoutineEventType.CheckinOccurred);

        var cleaning = await CleaningStepAsync(Now);

        Assert.Equal("cleaning_unassigned", alone.Text.Code);
        Assert.Equal((StayStepState.Scheduled, "cleaning_routine"), (cleaning.State, cleaning.Text.Code));
        Assert.DoesNotContain(await TasksAsync(), t => t.Type == StayTaskTypes.Cleaning && t.Booking.BookingId == _bookingId);
    }

    [PostgresFact]
    public async Task Cleaning_TheSupplierRefused_IsTheHostsAlthoughARoutineIsOn()
    {
        await AddRoutineAsync(RoutineEventType.AfterCheckout);
        await using (var db = _database!.CreateContext())
        {
            db.ServiceRequests.Add(new ServiceRequest
            {
                OrgId = _world.OrgId,
                PropertyId = _world.Granted.Id,
                BookingId = _bookingId,
                SupplierOrgId = _world.SupplierOrgId,
                Category = ServiceCategories.Cleaning,
                Status = ServiceRequestStatus.Rifiutato,
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(StayStepState.YourTurn, (await CleaningStepAsync(Now)).State);
    }

    [PostgresFact]
    public async Task Cleaning_TheAutomationFailed_IsTheHosts()
    {
        await AddRoutineAsync(RoutineEventType.AfterCheckout);
        await using (var db = _database!.CreateContext())
        {
            db.InternalActivities.Add(new InternalActivity
            {
                OrgId = _world.OrgId,
                PropertyId = _world.Granted.Id,
                ActivityType = nameof(ActivityType.CleaningDue),
                Action = ActivityAction.CompleteCheckOut,
                EntityType = InternalActivity.BookingEntityType,
                EntityId = _bookingId,
                Status = InternalActivity.StatusPending,
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(StayStepState.YourTurn, (await CleaningStepAsync(Now)).State);
    }

    [PostgresFact]
    public async Task Cleaning_StayBegunAndTheRoutineDidNotRun_IsListedAlthoughTheGuestArrivedBefore()
    {
        await AddRoutineAsync(RoutineEventType.CheckinOccurred);
        await using var db = _database!.CreateContext();
        async Task<IReadOnlyList<StayTask>> OnAsync(int day)
        {
            var journeys = Service(db, new DateTimeOffset(2026, 10, day, 8, 0, 0, TimeSpan.Zero), true);
            var page = await new StayTaskService(db, journeys).ListAsync(
                _world.OrgId, _world.OrgWide, new DateOnly(2026, 10, day), new DateOnly(2026, 10, 24), StayTaskWho.Me, null, null);
            return page.Days.SelectMany(d => d.Tasks).Where(t => t.Type == StayTaskTypes.Cleaning && t.Booking.BookingId == _bookingId).ToList();
        }

        Assert.Empty(await OnAsync(10));
        Assert.Single(await OnAsync(11));
    }

    [PostgresFact]
    public async Task Cleaning_AssignedToAMemberOfTheStaff_IsInProgress()
    {
        await using (var db = _database!.CreateContext())
        {
            db.InternalActivities.Add(new InternalActivity
            {
                OrgId = _world.OrgId,
                PropertyId = _world.Granted.Id,
                BookingId = _bookingId,
                StaffUserId = _world.CollaboratorId,
                ActivityType = InternalActivity.CleaningActivityType,
                Status = InternalActivity.StatusPending,
            });
            await db.SaveChangesAsync();
        }

        var cleaning = await CleaningStepAsync(Now);

        Assert.Equal((StayStepState.InProgress, "cleaning_assigned"), (cleaning.State, cleaning.Text.Code));
    }

    [PostgresFact]
    public async Task Cleaning_RequestedFromTheSupplier_WaitsForTheSupplier()
    {
        await using (var db = _database!.CreateContext())
        {
            db.ServiceRequests.Add(new ServiceRequest
            {
                OrgId = _world.OrgId,
                PropertyId = _world.Granted.Id,
                BookingId = _bookingId,
                SupplierOrgId = _world.SupplierOrgId,
                Category = ServiceCategories.Cleaning,
                Status = ServiceRequestStatus.Richiesto,
            });
            await db.SaveChangesAsync();
        }

        var cleaning = await CleaningStepAsync(Now);

        Assert.Equal((StayStepState.InProgress, StayActor.Supplier, "cleaning_requested"), (cleaning.State, cleaning.Actor, cleaning.Text.Code));
        Assert.DoesNotContain(await TasksAsync(), t => t.Type == StayTaskTypes.Cleaning && t.Booking.BookingId == _bookingId);
    }

    [PostgresFact]
    public async Task CheckIn_LinkTheSystemSendsLater_IsNotATaskOfTheHost_ButItIsOnceItsDayHasPassed()
    {
        var early = await StepAsync(Now, StayStepKeys.CheckIn);
        var late = await StepAsync(new DateTimeOffset(2026, 10, 8, 8, 0, 0, TimeSpan.Zero), StayStepKeys.CheckIn);

        Assert.Equal((StayStepState.Scheduled, "checkin_link_scheduled"), (early.State, early.Text.Code));
        Assert.Equal((StayActor.Host, "checkin_not_sent"), (late.Actor, late.Text.Code));
    }

    private async Task AddCalendarCleaningAsync()
    {
        await using var db = _database!.CreateContext();
        db.InternalActivities.Add(new InternalActivity
        {
            OrgId = _world.OrgId,
            PropertyId = _world.Granted.Id,
            BookingId = _bookingId,
            ActivityType = InternalActivity.CleaningActivityType,
            Status = InternalActivity.StatusPending,
        });
        await db.SaveChangesAsync();
    }

    private async Task AddRoutineAsync(RoutineEventType eventType, string eventConfig = "{}", string condition = "{}", bool testMode = false)
    {
        await using var db = _database!.CreateContext();
        db.Routines.Add(new Routine
        {
            OrgId = _world.OrgId,
            Name = "Pulizia all'uscita TEST",
            EventType = eventType,
            EventConfig = eventConfig,
            ConditionJson = condition,
            ActionsJson = """[{"type":"CreateCleaningRequest","config":{}}]""",
            TestMode = testMode,
        });
        await db.SaveChangesAsync();
    }

    private async Task<StayStep> CleaningStepAsync(DateTimeOffset now, bool routines = true) => await StepAsync(now, StayStepKeys.Cleaning, routines);

    private async Task<StayStep> StepAsync(DateTimeOffset now, string key, bool routines = true)
    {
        await using var db = _database!.CreateContext();
        var entry = await Service(db, now, routines).GetAsync(_world.OrgId, _bookingId);
        return entry!.Journey.Step(key)!;
    }

    private async Task<IReadOnlyList<StayTask>> TasksAsync()
    {
        await using var db = _database!.CreateContext();
        var entries = await Service(db, Now, true).ListAsync(_world.OrgId, _world.OrgWide, new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), null, false);
        return entries.SelectMany(StayTaskRules.FromJourney).ToList();
    }

    private static StayJourneyService Service(AppDbContext db, DateTimeOffset now, bool routines) =>
        new(db, new FakeTimeProvider(now), CommercialTestWorkspace.Configuration, Options.Create(new GuestCheckInOptions()),
            routines ? new TestFeatureFlags(FeatureFlags.Routines) : new TestFeatureFlags(), new ConditionEvaluator(NullLogger<ConditionEvaluator>.Instance));
}
