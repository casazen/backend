using Casazen.Infrastructure.Cleaning.Services;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class CleaningAutomationTests
{
    private static readonly DateTime CheckOutStart = new(2026, 10, 12, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime CheckOutEnd = new(2026, 10, 12, 10, 0, 0, DateTimeKind.Utc);

    private sealed class Rig : IDisposable
    {
        private Rig(ServiceRequestScenario scenario) => Scenario = scenario;

        public ServiceRequestScenario Scenario { get; }

        public Mock<IAlertRouter> Alerts { get; } = new();

        public CleaningAutomationService Automation { get; private set; } = null!;

        public InternalActivityService Activities { get; private set; } = null!;

        public Guid OrgId => Scenario.HostOrgId;

        public Guid BookingId => Scenario.BookingId;

        public static async Task<Rig> CreateAsync(bool routines = true)
        {
            var scenario = await ServiceRequestScenario.CreateAsync(recordEvents: true);
            CommercialTestWorkspace.Activate(await scenario.Db.Orgs.SingleAsync(o => o.Id == scenario.HostOrgId));
            await scenario.Db.SaveChangesAsync();
            scenario.Flags.Set(FeatureFlags.Routines, routines);
            var rig = new Rig(scenario);
            rig.Activities = new InternalActivityService(scenario.Db, NullLogger<InternalActivityService>.Instance, scenario.Clock);
            rig.Automation = new CleaningAutomationService(
                scenario.Db,
                scenario.Service,
                rig.Activities,
                rig.Alerts.Object,
                scenario.Flags,
                scenario.Clock,
                NullLogger<CleaningAutomationService>.Instance,
                scenario.Kit.Matcher, notifier: scenario.Notifier);
            return rig;
        }

        public async Task<PropertyCleaningSetup> SupplierSetupAsync(int price = 7500, int? duration = null, TimeOnly? start = null, bool active = true)
        {
            var setup = new PropertyCleaningSetup
            {
                OrgId = OrgId,
                PropertyId = Scenario.PropertyId,
                CleanerKind = PropertyCleanerKind.Supplier,
                SupplierOrgId = Scenario.SupplierOrgId,
                PriceCents = price,
                DurationMinutes = duration,
                StartTime = start,
                Active = active,
            };
            Scenario.Db.PropertyCleaningSetups.Add(setup);
            await Scenario.Db.SaveChangesAsync();
            Scenario.Db.ChangeTracker.Clear();
            return setup;
        }

        /// <summary>A staff setup for the host itself, an owner of its org who reaches every property (<paramref name="staffUserId"/> otherwise: a user the test adds).</summary>
        public async Task<PropertyCleaningSetup> StaffSetupAsync(string? staffUserId = null, int? price = 4000, bool memberOfTheOrg = true)
        {
            staffUserId ??= ServiceRequestScenario.HostUserId;
            if (memberOfTheOrg && !await Scenario.Db.OrgMembers.AnyAsync(m => m.UserId == staffUserId))
                Scenario.Db.OrgMembers.Add(new OrgMember { OrgId = OrgId, UserId = staffUserId, Role = OrgRole.Owner });

            var setup = new PropertyCleaningSetup
            {
                OrgId = OrgId,
                PropertyId = Scenario.PropertyId,
                CleanerKind = PropertyCleanerKind.Staff,
                StaffUserId = staffUserId,
                PriceCents = price,
            };
            Scenario.Db.PropertyCleaningSetups.Add(setup);
            await Scenario.Db.SaveChangesAsync();
            Scenario.Db.ChangeTracker.Clear();
            return setup;
        }

        /// <summary>A cleaning of the staff made before the option was removed: an activity of the member and its key, which the automation still follows when the stay moves or is cancelled.</summary>
        public async Task LegacyStaffCleaningAsync()
        {
            var start = CheckOutStart;
            var activity = await Activities.CreateActivityAsync(
                Scenario.PropertyId,
                ServiceRequestScenario.HostUserId,
                InternalActivity.CleaningActivityType,
                start,
                internalRate: 40m,
                rechargeToOwner: true,
                BookingId,
                "Pulizia automatica al check-out.");
            Scenario.Db.StayCleanings.Add(new StayCleaning
            {
                OrgId = OrgId,
                BookingId = BookingId,
                PropertyId = Scenario.PropertyId,
                CleanerKind = PropertyCleanerKind.Staff,
                InternalActivityId = activity.Id,
                ScheduledStartUtc = start,
                CreatedAt = Scenario.Clock.GetUtcNow().UtcDateTime,
                UpdatedAt = Scenario.Clock.GetUtcNow().UtcDateTime,
            });
            await Scenario.Db.SaveChangesAsync();
            Scenario.Db.ChangeTracker.Clear();
        }

        public async Task TrustSupplierAsync(List<Guid>? propertyIds = null)
        {
            Scenario.Db.TrustedSuppliers.Add(new TrustedSupplier
            {
                OrgId = OrgId,
                SupplierOrgId = Scenario.SupplierOrgId,
                AssignedPropertyIds = propertyIds ?? [],
                CreatedAt = Scenario.Clock.GetUtcNow().UtcDateTime,
            });
            await Scenario.Db.SaveChangesAsync();
            Scenario.Db.ChangeTracker.Clear();
        }

        public Task SupplierAutoAcceptsAsync() =>
            Scenario.Agenda.ReplaceSettingsAsync(Scenario.SupplierOrgId, new SupplierSettingsInput(true, true, true, true, SupplierAgendaDefaults.RespondWithinMinutes));

        public CleaningAutomationService AutomationWith(IServiceRequestService requests, IInternalActivityService? staffWork = null) =>
            new(Scenario.Db, requests, staffWork ?? Activities, Alerts.Object, Scenario.Flags, Scenario.Clock, NullLogger<CleaningAutomationService>.Instance);

        public async Task ChangeStayAsync(Action<Booking> change)
        {
            Scenario.Db.ChangeTracker.Clear();
            change(await Scenario.Db.Bookings.SingleAsync(b => b.Id == BookingId));
            await Scenario.Db.SaveChangesAsync();
            Scenario.Db.ChangeTracker.Clear();
        }

        public async Task ChangePropertyAsync(Action<Property> change)
        {
            Scenario.Db.ChangeTracker.Clear();
            change(await Scenario.Db.Properties.SingleAsync(p => p.Id == Scenario.PropertyId));
            await Scenario.Db.SaveChangesAsync();
            Scenario.Db.ChangeTracker.Clear();
        }

        public async Task PointKeyAtAsync(Guid serviceRequestId)
        {
            Scenario.Db.ChangeTracker.Clear();
            (await Scenario.Db.StayCleanings.SingleAsync(c => c.BookingId == BookingId)).ServiceRequestId = serviceRequestId;
            await Scenario.Db.SaveChangesAsync();
            Scenario.Db.ChangeTracker.Clear();
        }

        public async Task<ServiceRequest> PromoteBackupAsync(Guid primaryId)
        {
            var groupId = Guid.NewGuid();
            await Scenario.ChangeRequestAsync(
                primaryId,
                r =>
                {
                    r.GroupId = groupId;
                    r.GroupRole = ServiceRequestGroupRole.ReplacedPrimary;
                    r.Status = ServiceRequestStatus.Annullato;
                    r.CancelledBy = ServiceRequestActorParty.System;
                    r.CancellationReason = ServiceRequestCancellationReasons.NoResponse;
                });
            var primary = await Scenario.ReadAsync(primaryId);
            var backupSupplierOrgId = await Scenario.AddOtherSupplierAsync();
            return await Scenario.SeedAsync(
                ServiceRequestStatus.PresoInCarico,
                r =>
                {
                    r.GroupId = groupId;
                    r.GroupRole = ServiceRequestGroupRole.PromotedBackup;
                    r.ScheduledStartUtc = primary.ScheduledStartUtc;
                    r.ScheduledEndUtc = primary.ScheduledEndUtc;
                    r.EstimatedAmountCents = primary.EstimatedAmountCents;
                },
                backupSupplierOrgId);
        }

        public async Task<List<ServiceRequest>> RequestsAsync() =>
            await Scenario.Db.ServiceRequests.AsNoTracking().Where(r => r.BookingId == BookingId).ToListAsync();

        public async Task<List<InternalActivity>> StaffWorkAsync() =>
            await Scenario.Db.InternalActivities.AsNoTracking().Where(a => a.Action == null && a.BookingId == BookingId).ToListAsync();

        public async Task<List<InternalActivity>> TodosAsync(string type) =>
            await Scenario.Db.InternalActivities.AsNoTracking().Where(a => a.Action != null && a.EntityId == BookingId && a.ActivityType == type).ToListAsync();

        public async Task<StayCleaning> KeyAsync() => await Scenario.Db.StayCleanings.AsNoTracking().SingleAsync(c => c.BookingId == BookingId);

        public void VerifyAlerts(Times times) =>
            Alerts.Verify(
                a => a.RouteAlertAsync(
                    AlertType.BookingNeedsReview,
                    BookingId,
                    PopupAlert.BookingEntityType,
                    ServiceRequestScenario.HostUserId,
                    AlertUrgency.High,
                    It.IsAny<DateTime?>(),
                    It.IsAny<CancellationToken>()),
                times);

        public void Dispose() => Scenario.Dispose();
    }

    private static UsualCleaningPlanner PlannerOf(Rig rig) => new(rig.Scenario.Db, rig.Scenario.Flags, rig.Scenario.Clock);

    private static Task AddRoutineAsync(Rig rig, bool active)
    {
        rig.Scenario.Db.Routines.Add(new Routine
        {
            OrgId = rig.OrgId,
            Name = "Pulizia TEST",
            Active = active,
            ActionsJson = """[{"type":"CreateCleaningRequest"}]""",
        });
        return rig.Scenario.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task UsualCleaning_ConfirmedStayLeavingSoon_IsPlannedOnceWithTheSupplierOfTheProperty()
    {
        using var rig = await Rig.CreateAsync();
        rig.Scenario.Flags.Set(FeatureFlags.HostTaskAutomation, true);
        await rig.SupplierSetupAsync();
        var planner = PlannerOf(rig);

        Assert.Equal([new UsualCleaningStay(rig.OrgId, rig.BookingId)], await planner.DueAsync(default));
        Assert.Contains(rig.BookingId, await planner.CoveredAsync(rig.OrgId, [rig.BookingId], default));

        await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        rig.Scenario.Db.ChangeTracker.Clear();

        Assert.Single(await rig.Scenario.Db.ServiceRequests.AsNoTracking().Where(r => r.BookingId == rig.BookingId).ToListAsync());
        Assert.Empty(await planner.DueAsync(default));
        Assert.Empty(await planner.CoveredAsync(rig.OrgId, [rig.BookingId], default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UsualCleaning_OrgWithACleaningRoutine_IsLeftToTheRoutineEvenPaused(bool active)
    {
        using var rig = await Rig.CreateAsync();
        rig.Scenario.Flags.Set(FeatureFlags.HostTaskAutomation, true);
        await rig.SupplierSetupAsync();
        await AddRoutineAsync(rig, active);

        Assert.Empty(await PlannerOf(rig).DueAsync(default));
        Assert.Empty(await PlannerOf(rig).CoveredAsync(rig.OrgId, [rig.BookingId], default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UsualCleaning_CleaningRoutineInTestMode_DoesNotStopTheUsualCleaner(bool active)
    {
        using var rig = await Rig.CreateAsync();
        rig.Scenario.Flags.Set(FeatureFlags.HostTaskAutomation, true);
        await rig.SupplierSetupAsync();
        await AddRoutineAsync(rig, active);
        (await rig.Scenario.Db.Routines.SingleAsync()).TestMode = true;
        await rig.Scenario.Db.SaveChangesAsync();

        rig.Scenario.Flags.Set(FeatureFlags.DashboardTodayCards, false);
        Assert.Empty(await PlannerOf(rig).DueAsync(default));

        rig.Scenario.Flags.Set(FeatureFlags.DashboardTodayCards, true);
        Assert.Single(await PlannerOf(rig).DueAsync(default));
        Assert.Contains(rig.BookingId, await PlannerOf(rig).CoveredAsync(rig.OrgId, [rig.BookingId], default));
    }

    [Theory]
    [InlineData(RoutineEventType.BookingConfirmed, true, null, true)]
    [InlineData(RoutineEventType.BookingConfirmed, true, RoutineCodes.AiNotSelected, false)]
    [InlineData(RoutineEventType.BookingConfirmed, true, RoutineCodes.AiPlanInvalid, true)]
    [InlineData(RoutineEventType.BookingConfirmed, false, null, false)]
    [InlineData(RoutineEventType.CheckoutOccurred, true, null, false)]
    [InlineData(RoutineEventType.ReviewReceived, true, null, false)]
    public async Task UsualCleaning_AStayTheRoutineMissed_IsTakenByTheUsualCleaner(RoutineEventType eventType, bool active, string? answer, bool taken)
    {
        using var rig = await Rig.CreateAsync();
        rig.Scenario.Flags.Set(FeatureFlags.HostTaskAutomation, true);
        await rig.SupplierSetupAsync();
        await rig.ChangeStayAsync(b => b.CreatedAt = rig.Scenario.Clock.GetUtcNow().UtcDateTime.AddDays(-3));
        await AddRoutineAsync(rig, active);
        var routine = await rig.Scenario.Db.Routines.SingleAsync();
        routine.EventType = eventType;
        if (answer is not null)
        {
            var confirmed = new OutboxEvent { OrgId = rig.OrgId, EventType = DomainEventType.BookingConfirmed, EntityId = rig.BookingId, OccurredAt = rig.Scenario.Clock.GetUtcNow().UtcDateTime.AddDays(-3) };
            rig.Scenario.Db.OutboxEvents.Add(confirmed);
            rig.Scenario.Db.RoutineExecutions.Add(new RoutineExecution
            {
                OrgId = rig.OrgId,
                RoutineId = routine.Id,
                EventId = confirmed.Id.ToString("D"),
                Outcome = RoutineExecutionOutcomes.Success,
                ResultJson = new RoutineExecutionResult([RoutineActionResult.Skipped(0, RoutineActionType.CreateCleaningRequest, answer)], null, 1).ToJson(),
            });
        }

        await rig.Scenario.Db.SaveChangesAsync();
        var planner = new UsualCleaningPlanner(
            rig.Scenario.Db, rig.Scenario.Flags, rig.Scenario.Clock, new ConditionEvaluator(NullLogger<ConditionEvaluator>.Instance));

        Assert.Equal(taken, (await planner.DueAsync(default)).Contains(new UsualCleaningStay(rig.OrgId, rig.BookingId)));
        Assert.Equal(taken, (await planner.CoveredAsync(rig.OrgId, [rig.BookingId], default)).Contains(rig.BookingId));
    }

    [Fact]
    public async Task UsualCleaning_AStayJustConfirmed_WaitsForTheRoutine()
    {
        using var rig = await Rig.CreateAsync();
        rig.Scenario.Flags.Set(FeatureFlags.HostTaskAutomation, true);
        await rig.SupplierSetupAsync();
        await rig.ChangeStayAsync(b => b.CreatedAt = rig.Scenario.Clock.GetUtcNow().UtcDateTime.AddMinutes(-10));
        await AddRoutineAsync(rig, active: true);
        var planner = new UsualCleaningPlanner(
            rig.Scenario.Db, rig.Scenario.Flags, rig.Scenario.Clock, new ConditionEvaluator(NullLogger<ConditionEvaluator>.Instance));

        Assert.Empty(await planner.DueAsync(default));
    }

    [Fact]
    public async Task UsualCleaning_FlagOffSetupOffOrStayCancelledOrFarAway_PlansNothing()
    {
        using var rig = await Rig.CreateAsync();
        var setup = await rig.SupplierSetupAsync();
        var planner = PlannerOf(rig);
        rig.Scenario.Flags.Set(FeatureFlags.HostTaskAutomation, false);
        Assert.Empty(await planner.DueAsync(default));

        rig.Scenario.Flags.Set(FeatureFlags.HostTaskAutomation, true);
        await rig.ChangeStayAsync(b => b.CheckOutDate = b.CheckOutDate.AddDays(30));
        Assert.Empty(await planner.DueAsync(default));

        await rig.ChangeStayAsync(b => { b.CheckOutDate = b.CheckOutDate.AddDays(-30); b.Status = BookingStatus.Cancelled; });
        Assert.Empty(await planner.DueAsync(default));

        await rig.ChangeStayAsync(b => b.Status = BookingStatus.Confirmed);
        Assert.Single(await planner.DueAsync(default));
        (await rig.Scenario.Db.PropertyCleaningSetups.SingleAsync(c => c.Id == setup.Id)).Active = false;
        await rig.Scenario.Db.SaveChangesAsync();
        Assert.Empty(await planner.DueAsync(default));
    }

    [Fact]
    public async Task DescribeAsync_CleaningForStay_OnlyAttributesLinkedRequestToRoutine()
    {
        using var rig = await Rig.CreateAsync();
        var booking = await rig.Scenario.Db.Bookings.SingleAsync(b => b.Id == rig.BookingId);
        rig.Scenario.Db.Guests.Add(new Guest
        {
            Id = booking.GuestId,
            OrgId = rig.OrgId,
            FirstName = "Ada",
            LastName = "Rossi",
            Email = "ada@example.test"
        });
        await rig.Scenario.Db.SaveChangesAsync();
        await rig.SupplierSetupAsync(price: 7500);
        await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        var request = Assert.Single(await rig.RequestsAsync());
        var reader = new HostServiceRequestReader(rig.Scenario.Db,
            Microsoft.Extensions.Options.Options.Create(new Casazen.Core.Options.ServiceRequestOptions()));
        var result = await reader.DescribeAsync(rig.OrgId, [request]);
        Assert.True(result[request.Id].CreatedByCleaningRoutine);
        Assert.Empty(await reader.DescribeAsync(Guid.NewGuid(), [request]));

        var link = await rig.Scenario.Db.StayCleanings.SingleAsync(c => c.BookingId == rig.BookingId);
        link.ServiceRequestId = null;
        await rig.Scenario.Db.SaveChangesAsync();
        result = await reader.DescribeAsync(rig.OrgId, [request]);
        Assert.False(result[request.Id].CreatedByCleaningRoutine);
    }

    [Fact]
    public async Task CleaningAutomation_OncePerStay_Test()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync(price: 7500);

        var first = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        var again = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        var third = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal(CleaningAutomationOutcome.Created, first.Outcome);
        Assert.All([again, third], result => Assert.Equal(CleaningAutomationOutcome.AlreadyCreated, result.Outcome));
        Assert.All([again, third], result => Assert.Equal(first.ServiceRequestId, result.ServiceRequestId));
        var request = Assert.Single(await rig.RequestsAsync());
        Assert.Equal(first.ServiceRequestId, request.Id);
        Assert.Equal((ServiceCategories.Cleaning, ServiceRequestStatus.Richiesto, ServiceRequestRentalContext.ShortRent), (request.Category, request.Status, request.RentalContext));
        Assert.Equal(7500, request.EstimatedAmountCents);
        Assert.Null(request.QuotedAmountCents);
        Assert.Equal((rig.OrgId, rig.Scenario.PropertyId, rig.Scenario.SupplierOrgId), (request.OrgId, request.PropertyId, request.SupplierOrgId));
        Assert.Equal((CheckOutStart, CheckOutEnd), (request.ScheduledStartUtc, request.ScheduledEndUtc));
        Assert.Equal("Pulizia automatica al check-out. Prezzo concordato.", request.Notes);
        var key = await rig.KeyAsync();
        Assert.Equal((rig.OrgId, rig.Scenario.PropertyId, PropertyCleanerKind.Supplier, request.Id, CheckOutStart), (key.OrgId, key.PropertyId, key.CleanerKind, key.ServiceRequestId, key.ScheduledStartUtc));
        Assert.Null(key.InternalActivityId);
        Assert.Single(rig.Scenario.Emails.Snapshot(), e => e.Template == EmailTemplates.Names.ServiceRequestCreated);
    }

    [Theory]
    [InlineData(ServiceRequestStatus.Richiesto, true)]
    [InlineData(ServiceRequestStatus.PresoInCarico, true)]
    [InlineData(ServiceRequestStatus.InCorso, false)]
    [InlineData(ServiceRequestStatus.Completato, false)]
    [InlineData(ServiceRequestStatus.Annullato, false)]
    public async Task CleaningAutomation_CancelledBookingCancelsNotStarted_Test(ServiceRequestStatus status, bool cancelled)
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        var created = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        await rig.Scenario.ChangeRequestAsync(created.ServiceRequestId!.Value, r => r.Status = status);
        await rig.ChangeStayAsync(b => b.Status = BookingStatus.Cancelled);

        var result = await rig.Automation.FollowStayCancellationAsync(rig.OrgId, rig.BookingId);

        var request = await rig.Scenario.ReadAsync(created.ServiceRequestId!.Value);
        Assert.Equal(cancelled ? CleaningAutomationOutcome.Cancelled : CleaningAutomationOutcome.Unchanged, result.Outcome);
        if (cancelled)
        {
            Assert.Equal((ServiceRequestStatus.Annullato, ServiceRequestActorParty.Host, "Prenotazione annullata"), (request.Status, request.CancelledBy, request.CancellationReason));
            Assert.Equal(1, rig.Scenario.Emails.Snapshot().Count(e => e.Template == EmailTemplates.Names.ServiceRequestCancelledToSupplier));
        }
        else
        {
            Assert.Equal(status, request.Status);
            Assert.Null(request.CancellationReason);
        }
    }

    [Theory]
    [InlineData(InternalActivity.StatusPending, true)]
    [InlineData(InternalActivity.StatusInProgress, false)]
    [InlineData(InternalActivity.StatusCompleted, false)]
    public async Task CleaningAutomation_CancelledBookingCancelsAStaffActivityNotStarted_Test(string status, bool cancelled)
    {
        using var rig = await Rig.CreateAsync();
        await rig.LegacyStaffCleaningAsync();
        var activity = Assert.Single(await rig.StaffWorkAsync());
        await rig.Activities.UpdateStatusAsync(activity.Id, status);
        await rig.ChangeStayAsync(b => b.Status = BookingStatus.Cancelled);

        var result = await rig.Automation.FollowStayCancellationAsync(rig.OrgId, rig.BookingId);

        var after = Assert.Single(await rig.StaffWorkAsync());
        Assert.Equal(cancelled ? CleaningAutomationOutcome.Cancelled : CleaningAutomationOutcome.Unchanged, result.Outcome);
        Assert.Equal(cancelled ? InternalActivity.StatusCancelled : status, after.Status);
        if (cancelled)
            Assert.Null(after.CompletedAt);
    }

    /// <summary>
    /// Proof (money): the cancellation reads the stay as it is now. The event says the stay does not happen, but events come late and out of order: a cancellation that was undone since (the
    /// stay is due again: confirmed, checked in or checked out) cancels nothing, while a stay that is still cancelled, or is marked as a no-show, cancels its cleaning, a request and a
    /// staff activity alike.
    /// </summary>
    [Theory]
    [InlineData(BookingStatus.Confirmed, false, false)]
    [InlineData(BookingStatus.CheckedIn, false, false)]
    [InlineData(BookingStatus.CheckedOut, false, false)]
    [InlineData(BookingStatus.Cancelled, false, true)]
    [InlineData(BookingStatus.Confirmed, true, true)]
    public async Task CleaningAutomation_LateCancellationEventCancelsOnlyAStayThatDoesNotHappen_Test(BookingStatus status, bool noShow, bool cancelled)
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        var created = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        await rig.ChangeStayAsync(b =>
        {
            b.Status = status;
            b.NoShowAt = noShow ? new DateTime(2026, 10, 8, 18, 0, 0, DateTimeKind.Utc) : null;
        });

        var result = await rig.Automation.FollowStayCancellationAsync(rig.OrgId, rig.BookingId);

        var request = await rig.Scenario.ReadAsync(created.ServiceRequestId!.Value);
        Assert.Equal(cancelled ? CleaningAutomationOutcome.Cancelled : CleaningAutomationOutcome.Unchanged, result.Outcome);
        Assert.Equal(cancelled ? ServiceRequestStatus.Annullato : ServiceRequestStatus.Richiesto, request.Status);
        Assert.Equal(cancelled ? "Prenotazione annullata" : null, request.CancellationReason);
    }

    [Theory]
    [InlineData(InternalActivity.StatusPending)]
    [InlineData(InternalActivity.StatusInProgress)]
    [InlineData(InternalActivity.StatusCompleted)]
    public async Task CleaningAutomation_ACancelledStaffActivityCanNeverBeCompleted_Test(string status)
    {
        using var rig = await Rig.CreateAsync();
        await rig.LegacyStaffCleaningAsync();
        await rig.ChangeStayAsync(b => b.Status = BookingStatus.Cancelled);
        await rig.Automation.FollowStayCancellationAsync(rig.OrgId, rig.BookingId);
        var activity = Assert.Single(await rig.StaffWorkAsync());

        var error = await Assert.ThrowsAsync<DomainRuleException>(() => rig.Activities.UpdateStatusAsync(activity.Id, status));

        Assert.Equal((InternalActivityErrors.Cancelled, InternalActivityErrors.CancelledMessageKey), (error.Code, error.MessageKey));
        var after = Assert.Single(await rig.StaffWorkAsync());
        Assert.Equal((InternalActivity.StatusCancelled, (DateTime?)null), (after.Status, after.CompletedAt));
        var again = await rig.Activities.UpdateStatusAsync(activity.Id, InternalActivity.StatusCancelled);
        Assert.Equal(InternalActivity.StatusCancelled, again.Status);
    }

    [Theory]
    [InlineData(BookingStatus.Confirmed, false, false)]
    [InlineData(BookingStatus.Cancelled, false, true)]
    [InlineData(BookingStatus.Confirmed, true, true)]
    public async Task ALateCancellationEvent_CancelsTheStaffActivityOnlyOfAStayThatDoesNotHappen(BookingStatus status, bool noShow, bool cancelled)
    {
        using var rig = await Rig.CreateAsync();
        await rig.LegacyStaffCleaningAsync();
        await rig.ChangeStayAsync(b =>
        {
            b.Status = status;
            b.NoShowAt = noShow ? new DateTime(2026, 10, 8, 18, 0, 0, DateTimeKind.Utc) : null;
        });

        var result = await rig.Automation.FollowStayCancellationAsync(rig.OrgId, rig.BookingId);

        Assert.Equal(cancelled ? CleaningAutomationOutcome.Cancelled : CleaningAutomationOutcome.Unchanged, result.Outcome);
        Assert.Equal(cancelled ? InternalActivity.StatusCancelled : InternalActivity.StatusPending, Assert.Single(await rig.StaffWorkAsync()).Status);
    }

    [Fact]
    public async Task CleaningAutomation_OtherOrganizationNeverTouched_Test()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        // Both hosts have operations so this exercises isolation even after the module check succeeds.
        var otherOrg = Guid.NewGuid();
        rig.Scenario.Db.Orgs.Add(CommercialTestWorkspace.Create(otherOrg));
        await rig.Scenario.Db.SaveChangesAsync();

        var foreign = await rig.Automation.CreateForStayAsync(otherOrg, rig.BookingId);
        Assert.Equal((CleaningAutomationOutcome.Failed, CleaningAutomationCodes.StayNotFound), (foreign.Outcome, foreign.Code));
        Assert.Empty(await rig.RequestsAsync());
        Assert.Empty(rig.Scenario.Db.StayCleanings);

        var created = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        await rig.ChangeStayAsync(b => b.CheckOutDate = new DateTime(2026, 10, 14, 0, 0, 0, DateTimeKind.Utc));
        var moved = await rig.Automation.FollowStayDatesAsync(otherOrg, rig.BookingId);
        var cancelled = await rig.Automation.FollowStayCancellationAsync(otherOrg, rig.BookingId);
        var request = await rig.Scenario.ReadAsync(created.ServiceRequestId!.Value);

        Assert.All([moved, cancelled], result => Assert.Equal(CleaningAutomationOutcome.Unchanged, result.Outcome));
        Assert.Equal((ServiceRequestStatus.Richiesto, CheckOutStart), (request.Status, request.ScheduledStartUtc));

        var strangerRequest = await rig.Scenario.SeedAsync(ServiceRequestStatus.Richiesto, r => r.OrgId = otherOrg);
        await rig.PointKeyAtAsync(strangerRequest.Id);
        await rig.ChangeStayAsync(b => b.Status = BookingStatus.Cancelled);
        var viaKey = await rig.Automation.FollowStayCancellationAsync(rig.OrgId, rig.BookingId);
        Assert.Equal(CleaningAutomationOutcome.Unchanged, viaKey.Outcome);
        Assert.Equal(ServiceRequestStatus.Richiesto, (await rig.Scenario.ReadAsync(strangerRequest.Id)).Status);
    }

    [Fact]
    public async Task APropertyWithNoSetup_OrWithAnInactiveOne_IsNotAutomated()
    {
        using var rig = await Rig.CreateAsync();

        var none = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        await rig.SupplierSetupAsync(active: false);
        var inactive = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal(CleaningAutomationOutcome.NotConfigured, none.Outcome);
        Assert.Equal(CleaningAutomationOutcome.NotConfigured, inactive.Outcome);
        Assert.Empty(await rig.RequestsAsync());
        Assert.Empty(await rig.StaffWorkAsync());
        Assert.Empty(rig.Scenario.Db.StayCleanings);
        Assert.Empty(await rig.TodosAsync(nameof(ActivityType.CleaningDue)));
        rig.VerifyAlerts(Times.Never());
    }

    [Theory]
    [InlineData(BookingStatus.Pending, false)]
    [InlineData(BookingStatus.Cancelled, false)]
    [InlineData(BookingStatus.Confirmed, true)]
    [InlineData(BookingStatus.Confirmed, false)]
    [InlineData(BookingStatus.CheckedIn, false)]
    [InlineData(BookingStatus.CheckedOut, false)]
    public async Task OnlyAStayThatHappens_GetsACleaning(BookingStatus status, bool noShow)
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        await rig.ChangeStayAsync(b =>
        {
            b.Status = status;
            b.NoShowAt = noShow ? new DateTime(2026, 10, 8, 18, 0, 0, DateTimeKind.Utc) : null;
        });

        var result = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        var happens = !noShow && (status is BookingStatus.Confirmed or BookingStatus.CheckedIn or BookingStatus.CheckedOut);
        Assert.Equal(happens ? CleaningAutomationOutcome.Created : CleaningAutomationOutcome.StayNotActive, result.Outcome);
        Assert.Equal(happens ? 1 : 0, (await rig.RequestsAsync()).Count);
    }

    [Fact]
    public async Task ACleaningAskedForByHand_IsNotDoubled_ButACancelledOneIsNotACleaning()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        var byHand = await rig.Scenario.SeedAsync(ServiceRequestStatus.PresoInCarico);

        var planned = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        await rig.Scenario.ChangeRequestAsync(byHand.Id, r => r.Status = ServiceRequestStatus.Annullato);
        var afterCancel = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal(CleaningAutomationOutcome.AlreadyPlanned, planned.Outcome);
        Assert.Equal(CleaningAutomationOutcome.Created, afterCancel.Outcome);
        Assert.Equal(2, (await rig.RequestsAsync()).Count);
    }

    [Theory]
    [InlineData("Pending", null, true)]
    [InlineData("Pending", "assigned", false)]
    [InlineData("InProgress", null, false)]
    [InlineData("Completed", null, false)]
    public async Task CreateForStayAsync_OnlyUnassignedPendingWorkCanBeReplaced(string status, string? staff, bool replace)
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        var db = rig.Scenario.Db;
        var activity = new InternalActivity
        {
            OrgId = rig.OrgId,
            BookingId = rig.BookingId,
            PropertyId = rig.Scenario.PropertyId,
            ActivityType = InternalActivity.CleaningActivityType,
            Status = status,
            StaffUserId = staff,
            ScheduledAt = CheckOutStart,
        };
        db.InternalActivities.Add(activity);
        await db.SaveChangesAsync();
        var result = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        Assert.Equal(replace ? CleaningAutomationOutcome.Created : CleaningAutomationOutcome.AlreadyPlanned, result.Outcome);
        Assert.Equal(replace ? InternalActivity.StatusCancelled : status,
            await db.InternalActivities.AsNoTracking().Where(a => a.Id == activity.Id).Select(a => a.Status).SingleAsync());
        if (replace)
        {
            await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
            Assert.Equal(CheckOutStart, Assert.Single(await rig.RequestsAsync()).ScheduledStartUtc);
        }
    }

    [Fact]
    public async Task TheRoutinesAreOff_NothingIsReadOrWritten()
    {
        using var rig = await Rig.CreateAsync(routines: false);
        await rig.SupplierSetupAsync();

        var created = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        var moved = await rig.Automation.FollowStayDatesAsync(rig.OrgId, rig.BookingId);
        var cancelled = await rig.Automation.FollowStayCancellationAsync(rig.OrgId, rig.BookingId);

        Assert.All([created, moved, cancelled], result => Assert.Equal(CleaningAutomationOutcome.ModuleOff, result.Outcome));
        Assert.Empty(await rig.RequestsAsync());
    }

    [Fact]
    public async Task TheRequest_TakesTheTimeAndTheLengthOfTheSetup_OrOfTheProperty()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ChangePropertyAsync(p => p.CheckOutBy = new TimeOnly(11, 30));
        await rig.SupplierSetupAsync();

        var result = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        var request = await rig.Scenario.ReadAsync(result.ServiceRequestId!.Value);
        Assert.Equal((new DateTime(2026, 10, 12, 9, 30, 0, DateTimeKind.Utc), new DateTime(2026, 10, 12, 11, 30, 0, DateTimeKind.Utc)), (request.ScheduledStartUtc, request.ScheduledEndUtc));
    }

    [Fact]
    public async Task TheRequest_OfASetupWithATimeAndALength_StartsAndEndsAsTheSetupSays()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync(duration: 90, start: new TimeOnly(12, 0));

        var result = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        var request = await rig.Scenario.ReadAsync(result.ServiceRequestId!.Value);
        Assert.Equal((new DateTime(2026, 10, 12, 10, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 12, 11, 30, 0, DateTimeKind.Utc)), (request.ScheduledStartUtc, request.ScheduledEndUtc));
    }

    /// <summary>
    /// A supplier that cannot take the job (suspended since the setup was saved) makes no request and no key: the outcome is a failure with the code of the rule, and the host is told
    /// at once: the «To do» of a stay without a cleaning (once, also when the call is made again) and an alert to the people of the property.
    /// </summary>
    [Fact]
    public async Task ASupplierThatCannotTakeTheJob_FailsWithItsCode_AndTheHostIsTold()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        await rig.Scenario.SetSupplierStatusAsync(SupplierStatus.Suspended);

        var failed = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        var again = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.All([failed, again], result => Assert.Equal((CleaningAutomationOutcome.Failed, ServiceRequestErrorCodes.SupplierInactive), (result.Outcome, result.Code)));
        Assert.Empty(await rig.RequestsAsync());
        Assert.Empty(rig.Scenario.Db.StayCleanings);
        var todo = Assert.Single(await rig.TodosAsync(nameof(ActivityType.CleaningDue)));
        Assert.Equal((ActivityAction.CompleteCheckOut, InternalActivity.BookingEntityType, rig.Scenario.PropertyId), (todo.Action, todo.EntityType, todo.PropertyId));
        Assert.Equal("Check-out completato senza una pulizia richiesta", todo.Reason);
        rig.VerifyAlerts(Times.Exactly(2));
    }

    // Check-out at 10:00 in Rome (08:00 UTC), two hours of work.
    [Theory]
    [InlineData(8, 20, 8, 0)]
    [InlineData(9, 35, 11, 0)]
    [InlineData(10, 0, 11, 0)]
    [InlineData(15, 0, 16, 0)]
    public async Task ACleaningAskedLate_StartsAtTheFirstUsefulTimeOfTheDay(int hour, int minute, int expectedHour, int expectedMinute)
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        rig.Scenario.Clock.SetUtcNow(new DateTimeOffset(2026, 10, 12, hour, minute, 0, TimeSpan.Zero));
        var expected = new DateTime(2026, 10, 12, expectedHour, expectedMinute, 0, DateTimeKind.Utc);

        Assert.Equal(expected, (await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId)).Target!.ScheduledStartUtc);
        var result = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal(CleaningAutomationOutcome.Created, result.Outcome);
        Assert.Equal(expected, Assert.Single(await rig.RequestsAsync()).ScheduledStartUtc);
        Assert.Equal(expected, (await rig.KeyAsync()).ScheduledStartUtc);
        Assert.Equal(CleaningAutomationOutcome.Unchanged, (await rig.Automation.FollowStayDatesAsync(rig.OrgId, rig.BookingId)).Outcome);
    }

    [Fact]
    public async Task ACleaningAskedLate_WaitsForTheSupplierToBeFree()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        await rig.Scenario.SeedAsync(ServiceRequestStatus.PresoInCarico, r =>
        {
            r.BookingId = null;
            r.ScheduledStartUtc = CheckOutStart.AddHours(3);
            r.ScheduledEndUtc = CheckOutStart.AddHours(5);
        });
        rig.Scenario.Clock.SetUtcNow(new DateTimeOffset(CheckOutStart.AddHours(2)));

        await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal(CheckOutStart.AddMinutes(330), Assert.Single(await rig.RequestsAsync()).ScheduledStartUtc);
    }

    [Theory]
    [InlineData(17, false)]
    [InlineData(11, true)]
    public async Task ACleaningAskedTooLate_IsLeftToTheHost(int hour, bool guestArrivesToday)
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        if (guestArrivesToday)
        {
            await rig.ChangePropertyAsync(p => p.CheckInFrom = new TimeOnly(15, 0));
            rig.Scenario.Db.Bookings.Add(new Booking
            {
                OrgId = rig.OrgId,
                PropertyId = rig.Scenario.PropertyId,
                Status = BookingStatus.Confirmed,
                CheckInDate = new DateTime(2026, 10, 12, 0, 0, 0, DateTimeKind.Utc),
                CheckOutDate = new DateTime(2026, 10, 15, 0, 0, 0, DateTimeKind.Utc),
            });
            await rig.Scenario.Db.SaveChangesAsync();
        }

        rig.Scenario.Clock.SetUtcNow(new DateTimeOffset(2026, 10, 12, hour, 0, 0, TimeSpan.Zero));

        Assert.Equal(CleaningAutomationCodes.NoTimeLeft, (await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId)).Code);
        var result = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal((CleaningAutomationOutcome.Failed, CleaningAutomationCodes.NoTimeLeft), (result.Outcome, result.Code));
        Assert.Empty(await rig.RequestsAsync());
        Assert.Single(await rig.TodosAsync(nameof(ActivityType.CleaningDue)));
    }

    [Fact]
    public async Task ASupplierBusyAtThatTime_FailsWithItsCode_AndLeavesNothingBehind()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        // The supplier took another job that overlaps the cleaning (a request it already took at the same time).
        await rig.Scenario.SeedAsync(ServiceRequestStatus.PresoInCarico, r =>
        {
            r.BookingId = null;
            r.ScheduledStartUtc = CheckOutStart.AddMinutes(30);
            r.ScheduledEndUtc = CheckOutStart.AddMinutes(150);
        });

        var result = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal((CleaningAutomationOutcome.Failed, ServiceRequestErrorCodes.CommitmentConflict), (result.Outcome, result.Code));
        Assert.Empty(await rig.RequestsAsync());
        Assert.Empty(rig.Scenario.Db.StayCleanings);
        Assert.Single(await rig.TodosAsync(nameof(ActivityType.CleaningDue)));
    }

    /// <summary>
    /// Proof (money): an unexpected error while the request is made (the service fails with something that is not a rule: a database error, a timeout) is a failure of the cleaning like any
    /// other, and it never waits for the bus to deliver the event again (the engine runs a routine once for each event, so a second delivery would run nothing): the outcome is Failed with
    /// the generic code, what the failed attempt left in the unit of work is forgotten (not saved with the «To do»), the host is told at once with the «To do» of a stay without a cleaning
    /// (once) and an alert, and no key is left behind.
    /// </summary>
    [Fact]
    public async Task CleaningAutomation_UnexpectedErrorFailsTheCleaningAndTheHostIsTold_Test()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        var requests = new Mock<IServiceRequestService>(MockBehavior.Strict);
        requests
            .Setup(s => s.CreateAsync(It.IsAny<CreateServiceRequestCommand>(), It.IsAny<CancellationToken>()))
            .Returns<CreateServiceRequestCommand, CancellationToken>((command, _) =>
            {
                rig.Scenario.Db.ServiceRequests.Add(new ServiceRequest
                {
                    OrgId = command.OrgId,
                    PropertyId = command.PropertyId,
                    BookingId = command.BookingId,
                    SupplierOrgId = command.SupplierOrgId,
                    Category = ServiceCategories.Cleaning,
                    RentalContext = ServiceRequestRentalContext.ShortRent,
                });
                throw new InvalidOperationException("the database does not answer");
            });
        var automation = rig.AutomationWith(requests.Object);

        var failed = await automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        var again = await automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.All([failed, again], result => Assert.Equal((CleaningAutomationOutcome.Failed, CleaningAutomationCodes.CreationFailed), (result.Outcome, result.Code)));
        Assert.Empty(await rig.RequestsAsync());
        Assert.Empty(rig.Scenario.Db.StayCleanings);
        Assert.Single(await rig.TodosAsync(nameof(ActivityType.CleaningDue)));
        rig.VerifyAlerts(Times.Exactly(2));
    }

    [Fact]
    public async Task ACancelledCall_IsNotAFailureOfTheCleaning()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        var requests = new Mock<IServiceRequestService>(MockBehavior.Strict);
        requests
            .Setup(s => s.CreateAsync(It.IsAny<CreateServiceRequestCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(() => rig.AutomationWith(requests.Object).CreateForStayAsync(rig.OrgId, rig.BookingId));

        Assert.Empty(await rig.TodosAsync(nameof(ActivityType.CleaningDue)));
        rig.VerifyAlerts(Times.Never());
    }

    /// <summary>The staff option is gone: a setup saved before it was removed stays stopped, the host is asked (to-do and alert) to choose a supplier, and nothing is created.</summary>
    [Fact]
    public async Task AStaffSetupSavedBefore_IsNotRun_AndAsksTheHostToChooseASupplier()
    {
        using var rig = await Rig.CreateAsync();
        await rig.StaffSetupAsync();

        var result = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal((CleaningAutomationOutcome.Failed, CleaningAutomationCodes.StaffNotSupported), (result.Outcome, result.Code));
        Assert.Empty(await rig.StaffWorkAsync());
        Assert.Empty(await rig.RequestsAsync());
        Assert.Empty(rig.Scenario.Db.StayCleanings);
        Assert.Single(await rig.TodosAsync(nameof(ActivityType.CleaningDue)));
        rig.VerifyAlerts(Times.Once());
    }

    /// <summary>Nothing is converted: a supplier that works in francs cleans a property in francs, and the request carries that currency.</summary>
    [Theory]
    [InlineData("CHF", false)]
    [InlineData("EUR", true)]
    public async Task ASupplierThatWorksInTheCurrencyOfTheProperty_GetsTheRequestInThatCurrency(string primary, bool dual)
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        await rig.ChangePropertyAsync(p => p.Currency = "CHF");
        var supplier = await rig.Scenario.Db.SupplierProfiles.SingleAsync(sp => sp.OrgId == rig.Scenario.SupplierOrgId);
        supplier.Currency = primary;
        supplier.AcceptsEurAndChfCleaning = dual;
        await rig.Scenario.Db.SaveChangesAsync();

        var result = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal(CleaningAutomationOutcome.Created, result.Outcome);
        var request = Assert.Single(await rig.RequestsAsync());
        Assert.Equal("CHF", request.Currency);
    }

    [Fact]
    public async Task CleaningAutomation_SupplierForAPropertyInAnotherCurrencyGetsNoRequest_Test()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        await rig.ChangePropertyAsync(p => p.Currency = "CHF");

        var result = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal((CleaningAutomationOutcome.Failed, CleaningAutomationCodes.SupplierCurrencyMismatch), (result.Outcome, result.Code));
        Assert.Empty(await rig.RequestsAsync());
        Assert.Empty(rig.Scenario.Db.StayCleanings);
        Assert.Single(await rig.TodosAsync(nameof(ActivityType.CleaningDue)));
    }

    [Fact]
    public async Task CreateForStayAsync_CrossCurrencySuppliersOn_SendsTheRequestInThePropertyCurrencyAtTheAgreedPrice()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        await rig.ChangePropertyAsync(p => p.Currency = "CHF");
        rig.Scenario.Flags.Set(FeatureFlags.CrossCurrencySuppliers, true);

        var result = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal(CleaningAutomationOutcome.Created, result.Outcome);
        var request = Assert.Single(await rig.RequestsAsync());
        var setup = await rig.Scenario.Db.PropertyCleaningSetups.AsNoTracking().SingleAsync();
        Assert.Equal(("CHF", setup.PriceCents), (request.Currency, request.EstimatedAmountCents));
        Assert.Empty(await rig.TodosAsync(nameof(ActivityType.CleaningDue)));
    }

    [Fact]
    public async Task TheToDoOfAStayWithoutACleaning_IsClosedWhenTheCleaningIsMade()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        await rig.Activities.CreateAsync(
            new CreateTodoRequest
            {
                Type = ActivityType.CleaningDue,
                Action = ActivityAction.CompleteCheckOut,
                EntityType = InternalActivity.BookingEntityType,
                EntityId = rig.BookingId,
                Urgency = ActivityUrgency.Low,
                PropertyId = rig.Scenario.PropertyId,
            },
            CancellationToken.None);

        await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        var todo = Assert.Single(await rig.TodosAsync(nameof(ActivityType.CleaningDue)));
        Assert.Equal((InternalActivity.StatusCompleted, InternalActivity.ClosedBySystem), (todo.Status, todo.ClosedBy));
    }

    [Fact]
    public async Task PaidLateCheckout_MovesTakenCleaningOnceAndKeepsDuration()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync(duration: 90);
        var created = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        await rig.Scenario.ChangeRequestAsync(created.ServiceRequestId!.Value, r => r.Status = ServiceRequestStatus.PresoInCarico);
        var db = rig.Scenario.Db;
        var order = new GuestHostExtraOrder
        {
            BookingId = rig.BookingId,
            OrgId = rig.OrgId,
            AgreedCalendar = GuestHostExtraCalendar.LateCheckOut,
            AgreedTime = new TimeOnly(13, 30),
            Status = GuestHostExtraStatus.ReadyToPay,
        };
        db.GuestHostExtraOrders.Add(order);
        await db.SaveChangesAsync();
        Assert.Equal(CleaningAutomationOutcome.Unchanged, (await rig.Automation.FollowStayDatesAsync(rig.OrgId, rig.BookingId)).Outcome);
        await GuestExtraFiscalPayment.SavePaidAsync(db, order, default);
        var row = await db.OutboxEvents.SingleAsync(e => e.EventType == DomainEventType.LateCheckoutConfirmed);
        var handler = new CleaningBookingChangesHandler(rig.Automation, NullLogger<CleaningBookingChangesHandler>.Instance);
        rig.Scenario.ForgetNotifications();
        var evt = DomainEventTypeMap.Create(row);
        await handler.HandleAsync(evt, default);
        await handler.HandleAsync(evt, default);
        var request = Assert.Single(await rig.RequestsAsync());
        Assert.Equal(ServiceRequestStatus.PresoInCarico, request.Status);
        Assert.Equal(CheckOutStart.AddMinutes(210), request.ScheduledStartUtc);
        Assert.Equal(CheckOutStart.AddMinutes(300), request.ScheduledEndUtc);
        Assert.Single(rig.Scenario.Pushes);
    }

    [Theory]
    [InlineData(GuestHostExtraStatus.Fulfilled, 13, 180)]
    [InlineData(GuestHostExtraStatus.Paid, 10, 60)]
    [InlineData(GuestHostExtraStatus.Requested, 13, 60)]
    [InlineData(GuestHostExtraStatus.Cancelled, 13, 60)]
    public async Task Creation_OnlyConfirmedDepartureCanDelaySetup(GuestHostExtraStatus status, int hour, int delay)
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync(start: new TimeOnly(11, 0));
        rig.Scenario.Db.GuestHostExtraOrders.Add(new GuestHostExtraOrder
        {
            BookingId = rig.BookingId,
            OrgId = rig.OrgId,
            AgreedCalendar = GuestHostExtraCalendar.LateCheckOut,
            AgreedTime = new TimeOnly(hour, 0),
            Status = status,
        });
        await rig.Scenario.Db.SaveChangesAsync();
        await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        Assert.Equal(CheckOutStart.AddMinutes(delay), Assert.Single(await rig.RequestsAsync()).ScheduledStartUtc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnclosedCleaning_RemindsThenEscalatesOnlyIfStillOpen(bool completed)
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        var created = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        var id = created.ServiceRequestId!.Value;
        await rig.Scenario.ChangeRequestAsync(id, r => r.Status = ServiceRequestStatus.PresoInCarico);
        var db = rig.Scenario.Db;
        var handler = new CleaningCompletionHandler(db, rig.Scenario.Notifier, rig.Scenario.Flags);
        rig.Scenario.ForgetNotifications();
        await CleaningCompletionHandler.ScheduleAsync(db, CheckOutEnd.AddMinutes(-1), default);
        Assert.False(await db.OutboxEvents.AnyAsync(e => e.EventType == DomainEventType.CleaningCompletionReminder));
        await CleaningCompletionHandler.ScheduleAsync(db, CheckOutEnd, default);
        await CleaningCompletionHandler.ScheduleAsync(db, CheckOutEnd, default);
        var reminder = await db.OutboxEvents.SingleAsync(e => e.EventType == DomainEventType.CleaningCompletionReminder);
        await handler.HandleAsync(DomainEventTypeMap.Create(reminder), default);
        Assert.Single(rig.Scenario.Pushes);
        reminder.DispatchedAt = CheckOutEnd;
        await db.SaveChangesAsync();
        await CleaningCompletionHandler.ScheduleAsync(db, CheckOutEnd.AddMinutes(59), default);
        Assert.False(await db.OutboxEvents.AnyAsync(e => e.EventType == DomainEventType.CleaningCompletionEscalation));
        await CleaningCompletionHandler.ScheduleAsync(db, CheckOutEnd.AddHours(1), default);
        await CleaningCompletionHandler.ScheduleAsync(db, CheckOutEnd.AddHours(2), default);
        var escalation = await db.OutboxEvents.SingleAsync(e => e.EventType == DomainEventType.CleaningCompletionEscalation);
        Assert.Contains(rig.BookingId.ToString(), escalation.PayloadJson, StringComparison.Ordinal);
        if (completed)
            await rig.Scenario.ChangeRequestAsync(id, r => r.Status = ServiceRequestStatus.Completato);
        await handler.HandleAsync(DomainEventTypeMap.Create(escalation), default);
        Assert.Equal(completed ? 1 : 2, rig.Scenario.Pushes.Count);
        Assert.Equal(completed ? ServiceRequestStatus.Completato : ServiceRequestStatus.PresoInCarico, Assert.Single(await rig.RequestsAsync()).Status);
    }

    [Fact]
    public async Task ARequestNobodyAnswered_MovesWithTheCheckOutDay()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        var created = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        await rig.ChangeStayAsync(b => b.CheckOutDate = new DateTime(2026, 10, 14, 0, 0, 0, DateTimeKind.Utc));

        var result = await rig.Automation.FollowStayDatesAsync(rig.OrgId, rig.BookingId);
        var again = await rig.Automation.FollowStayDatesAsync(rig.OrgId, rig.BookingId);

        Assert.Equal((CleaningAutomationOutcome.Moved, created.ServiceRequestId), (result.Outcome, result.ServiceRequestId));
        Assert.Equal(CleaningAutomationOutcome.Unchanged, again.Outcome);
        var request = await rig.Scenario.ReadAsync(created.ServiceRequestId!.Value);
        Assert.Equal((new DateTime(2026, 10, 14, 8, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 14, 10, 0, 0, DateTimeKind.Utc), ServiceRequestStatus.Richiesto), (request.ScheduledStartUtc, request.ScheduledEndUtc, request.Status));
        Assert.Equal(new DateTime(2026, 10, 14, 8, 0, 0, DateTimeKind.Utc), (await rig.KeyAsync()).ScheduledStartUtc);
        Assert.Empty(await rig.TodosAsync(nameof(ActivityType.CleaningDateChanged)));
    }

    [Fact]
    public async Task AChangeThatLeavesTheCheckOutDay_MovesNothing()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        var withoutKey = await rig.Automation.FollowStayDatesAsync(rig.OrgId, rig.BookingId);
        await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        await rig.ChangeStayAsync(b => b.NumberOfGuests = 3);

        var result = await rig.Automation.FollowStayDatesAsync(rig.OrgId, rig.BookingId);

        Assert.Equal(CleaningAutomationOutcome.Unchanged, withoutKey.Outcome);
        Assert.Equal(CleaningAutomationOutcome.Unchanged, result.Outcome);
        Assert.Equal(CheckOutStart, Assert.Single(await rig.RequestsAsync()).ScheduledStartUtc);
    }

    [Theory]
    [InlineData("taken")]
    [InlineData("proposed")]
    [InlineData("quote")]
    [InlineData("group")]
    public async Task ARequestWithSomethingAgreed_IsLeftToTheHost(string state)
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        var created = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        await rig.Scenario.ChangeRequestAsync(created.ServiceRequestId!.Value, r =>
        {
            switch (state)
            {
                case "taken":
                    r.Status = ServiceRequestStatus.PresoInCarico;
                    break;
                case "proposed":
                    r.ProposedStartUtc = CheckOutStart.AddHours(2);
                    r.ProposedEndUtc = CheckOutStart.AddHours(4);
                    r.ProposedAt = CheckOutStart.AddDays(-1);
                    break;
                case "quote":
                    r.QuoteSentAt = CheckOutStart.AddDays(-1);
                    r.QuoteLinesJson = """[{"label":"Pulizia","amountCents":8000}]""";
                    r.QuoteTotalCents = 8000;
                    break;
                default:
                    r.GroupId = Guid.NewGuid();
                    r.GroupRole = ServiceRequestGroupRole.Primary;
                    break;
            }
        });
        await rig.ChangeStayAsync(b => b.CheckOutDate = new DateTime(2026, 10, 14, 0, 0, 0, DateTimeKind.Utc));

        var result = await rig.Automation.FollowStayDatesAsync(rig.OrgId, rig.BookingId);
        var again = await rig.Automation.FollowStayDatesAsync(rig.OrgId, rig.BookingId);

        Assert.All([result, again], r => Assert.Equal(CleaningAutomationOutcome.HostToDecide, r.Outcome));
        var request = await rig.Scenario.ReadAsync(created.ServiceRequestId!.Value);
        Assert.Equal(CheckOutStart, request.ScheduledStartUtc);
        Assert.Equal(CheckOutStart, (await rig.KeyAsync()).ScheduledStartUtc);
        var todo = Assert.Single(await rig.TodosAsync(nameof(ActivityType.CleaningDateChanged)));
        Assert.Equal((ActivityAction.ReviewBooking, ActivityUrgency.High, CheckOutStart), (todo.Action, todo.Urgency, todo.Deadline));
        Assert.Equal("Le date del soggiorno sono cambiate: la pulizia è già stata presa in carico, decidi se spostarla o annullarla", todo.Reason);
        rig.VerifyAlerts(Times.Exactly(2));
    }

    /// <summary>A supplier busy at the new time: the request cannot be moved, so the host decides instead of the change failing.</summary>
    [Fact]
    public async Task ARequestThatCannotBeMoved_IsLeftToTheHost()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        var created = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        await rig.Scenario.SeedAsync(ServiceRequestStatus.PresoInCarico, r =>
        {
            r.BookingId = null;
            r.ScheduledStartUtc = new DateTime(2026, 10, 14, 8, 30, 0, DateTimeKind.Utc);
            r.ScheduledEndUtc = new DateTime(2026, 10, 14, 11, 0, 0, DateTimeKind.Utc);
        });
        await rig.ChangeStayAsync(b => b.CheckOutDate = new DateTime(2026, 10, 14, 0, 0, 0, DateTimeKind.Utc));

        var result = await rig.Automation.FollowStayDatesAsync(rig.OrgId, rig.BookingId);

        Assert.Equal((CleaningAutomationOutcome.HostToDecide, ServiceRequestErrorCodes.CommitmentConflict), (result.Outcome, result.Code));
        Assert.Equal(CheckOutStart, (await rig.Scenario.ReadAsync(created.ServiceRequestId!.Value)).ScheduledStartUtc);
        Assert.Single(await rig.TodosAsync(nameof(ActivityType.CleaningDateChanged)));
    }

    [Fact]
    public async Task CleaningAutomation_CancelledBookingCancelsThePromotedBackup_Test()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        var created = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        var primaryId = created.ServiceRequestId!.Value;
        var backup = await rig.PromoteBackupAsync(primaryId);
        await rig.ChangeStayAsync(b => b.Status = BookingStatus.Cancelled);

        var result = await rig.Automation.FollowStayCancellationAsync(rig.OrgId, rig.BookingId);

        Assert.Equal((CleaningAutomationOutcome.Cancelled, backup.Id), (result.Outcome, result.ServiceRequestId));
        var cancelled = await rig.Scenario.ReadAsync(backup.Id);
        Assert.Equal((ServiceRequestStatus.Annullato, ServiceRequestActorParty.Host, "Prenotazione annullata"), (cancelled.Status, cancelled.CancelledBy, cancelled.CancellationReason));
        var replaced = await rig.Scenario.ReadAsync(primaryId);
        Assert.Equal((ServiceRequestStatus.Annullato, ServiceRequestActorParty.System, ServiceRequestCancellationReasons.NoResponse), (replaced.Status, replaced.CancelledBy, replaced.CancellationReason));
        Assert.Equal(1, rig.Scenario.Emails.Snapshot().Count(e => e.Template == EmailTemplates.Names.ServiceRequestCancelledToSupplier));
    }

    [Fact]
    public async Task APromotedBackup_IsTheJobTheChangeOfDatesLeavesToTheHost()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        var created = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        var backup = await rig.PromoteBackupAsync(created.ServiceRequestId!.Value);
        await rig.ChangeStayAsync(b => b.CheckOutDate = new DateTime(2026, 10, 14, 0, 0, 0, DateTimeKind.Utc));

        var result = await rig.Automation.FollowStayDatesAsync(rig.OrgId, rig.BookingId);

        Assert.Equal((CleaningAutomationOutcome.HostToDecide, backup.Id), (result.Outcome, result.ServiceRequestId));
        Assert.Equal(CheckOutStart, (await rig.Scenario.ReadAsync(backup.Id)).ScheduledStartUtc);
        Assert.Equal(ServiceRequestStatus.Annullato, (await rig.Scenario.ReadAsync(created.ServiceRequestId!.Value)).Status);
        Assert.Single(await rig.TodosAsync(nameof(ActivityType.CleaningDateChanged)));
        rig.VerifyAlerts(Times.Once());
    }

    [Theory]
    [InlineData(InternalActivity.StatusPending, true)]
    [InlineData(InternalActivity.StatusInProgress, false)]
    [InlineData(InternalActivity.StatusCompleted, false)]
    public async Task AStaffActivity_MovesWithTheStayUnlessItStarted(string status, bool moves)
    {
        using var rig = await Rig.CreateAsync();
        await rig.LegacyStaffCleaningAsync();
        var activity = Assert.Single(await rig.StaffWorkAsync());
        await rig.Activities.UpdateStatusAsync(activity.Id, status);
        await rig.ChangeStayAsync(b => b.CheckOutDate = new DateTime(2026, 10, 14, 0, 0, 0, DateTimeKind.Utc));

        var result = await rig.Automation.FollowStayDatesAsync(rig.OrgId, rig.BookingId);

        var expected = moves ? new DateTime(2026, 10, 14, 8, 0, 0, DateTimeKind.Utc) : CheckOutStart;
        Assert.Equal(moves ? CleaningAutomationOutcome.Moved : CleaningAutomationOutcome.Unchanged, result.Outcome);
        Assert.Equal(expected, Assert.Single(await rig.StaffWorkAsync()).ScheduledAt);
        Assert.Equal(moves ? expected : CheckOutStart, (await rig.KeyAsync()).ScheduledStartUtc);
    }

    [Fact]
    public async Task ACleaningTheHostAskedForByHand_IsNeverMovedNorCancelled()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierSetupAsync();
        var byHand = await rig.Scenario.SeedAsync(ServiceRequestStatus.Richiesto, r =>
        {
            r.ScheduledStartUtc = CheckOutStart;
            r.ScheduledEndUtc = CheckOutEnd;
        });
        await rig.ChangeStayAsync(b => b.CheckOutDate = new DateTime(2026, 10, 14, 0, 0, 0, DateTimeKind.Utc));

        var moved = await rig.Automation.FollowStayDatesAsync(rig.OrgId, rig.BookingId);
        var cancelled = await rig.Automation.FollowStayCancellationAsync(rig.OrgId, rig.BookingId);

        Assert.All([moved, cancelled], result => Assert.Equal(CleaningAutomationOutcome.Unchanged, result.Outcome));
        var request = await rig.Scenario.ReadAsync(byHand.Id);
        Assert.Equal((ServiceRequestStatus.Richiesto, CheckOutStart), (request.Status, request.ScheduledStartUtc));
    }

    [Fact]
    public async Task Preview_NamesTheSupplierThatWouldBeAsked_AndWritesNothing()
    {
        using var rig = await Rig.CreateAsync();
        rig.Scenario.Flags.Set(FeatureFlags.SupplierRequestBackups, true);
        await rig.SupplierSetupAsync(price: 7500);

        var preview = await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal(CleaningAutomationOutcome.Created, preview.Outcome);
        Assert.Null(preview.Code);
        Assert.Equal(
            new CleaningAutomationTarget(PropertyCleanerKind.Supplier, "Supplier Srl", false, CheckOutStart, "Europe/Rome", 120, 7500, "EUR", SupplierMustAccept: true, BackupSuppliers: true,
                ServiceRequestAutoAcceptCodes.NotTrusted),
            preview.Target);
        Assert.Empty(await rig.RequestsAsync());
        Assert.Empty(rig.Scenario.Db.StayCleanings);
        rig.VerifyAlerts(Times.Never());

        var created = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);
        Assert.Equal(CleaningAutomationOutcome.Created, created.Outcome);
        Assert.Equal(CleaningAutomationOutcome.AlreadyCreated, (await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId)).Outcome);
    }

    [Fact]
    public async Task Preview_OfATrustedSupplier_SaysSo()
    {
        using var rig = await Rig.CreateAsync();
        rig.Scenario.Db.TrustedSuppliers.Add(new TrustedSupplier { OrgId = rig.OrgId, SupplierOrgId = rig.Scenario.SupplierOrgId });
        await rig.Scenario.Db.SaveChangesAsync();
        await rig.SupplierSetupAsync();

        var preview = await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId);

        Assert.True(preview.Target!.TrustedSupplier);
    }

    [Fact]
    public async Task TrustedSupplierWithAutoAccept_AndAFreeTime_TakesTheCleaningAtOnce()
    {
        using var rig = await Rig.CreateAsync();
        rig.Scenario.Flags.Set(FeatureFlags.SupplierRequestBackups, true);
        await rig.TrustSupplierAsync();
        await rig.SupplierAutoAcceptsAsync();
        await rig.SupplierSetupAsync(price: 7500);

        var preview = await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId);
        var created = await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal((false, false, (string?)null), (preview.Target!.SupplierMustAccept, preview.Target.BackupSuppliers, preview.Target.MustAcceptCode));
        Assert.Equal(CleaningAutomationOutcome.Created, created.Outcome);
        var request = Assert.Single(await rig.RequestsAsync());
        Assert.Equal((ServiceRequestStatus.PresoInCarico, true), (request.Status, request.AutoAccepted));
        Assert.Equal((CheckOutStart, CheckOutEnd, 7500), (request.ScheduledStartUtc, request.ScheduledEndUtc, request.EstimatedAmountCents));
        Assert.Null(request.ResponseDueAt);
        Assert.Null(request.GroupId);
    }

    [Fact]
    public async Task AMarketplaceSupplier_AlwaysHasToAccept_EvenWithAutoAcceptOn()
    {
        using var rig = await Rig.CreateAsync();
        await rig.SupplierAutoAcceptsAsync();
        await rig.SupplierSetupAsync();

        var preview = await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId);
        await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal((true, ServiceRequestAutoAcceptCodes.NotTrusted), (preview.Target!.SupplierMustAccept, preview.Target.MustAcceptCode));
        var request = Assert.Single(await rig.RequestsAsync());
        Assert.Equal((ServiceRequestStatus.Richiesto, false), (request.Status, request.AutoAccepted));
        Assert.NotNull(request.ResponseDueAt);
    }

    [Fact]
    public async Task ASupplierTrustedForAnotherPropertyOnly_HasToAccept()
    {
        using var rig = await Rig.CreateAsync();
        await rig.TrustSupplierAsync([Guid.NewGuid()]);
        await rig.SupplierAutoAcceptsAsync();
        await rig.SupplierSetupAsync();

        await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal(ServiceRequestStatus.Richiesto, Assert.Single(await rig.RequestsAsync()).Status);
        Assert.Equal(
            ServiceRequestAutoAcceptCodes.NotTrusted,
            await rig.Scenario.Service.AgreedRequestAutoAcceptBlockerAsync(rig.OrgId, rig.Scenario.PropertyId, rig.Scenario.SupplierOrgId, CheckOutStart, 120));
    }

    [Fact]
    public async Task ATrustedSupplierThatDidNotTurnAutoAcceptOn_HasToAccept()
    {
        using var rig = await Rig.CreateAsync();
        await rig.TrustSupplierAsync();
        await rig.SupplierSetupAsync();

        var preview = await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId);
        await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal(ServiceRequestAutoAcceptCodes.Off, preview.Target!.MustAcceptCode);
        Assert.Equal(ServiceRequestStatus.Richiesto, Assert.Single(await rig.RequestsAsync()).Status);
    }

    [Fact]
    public async Task ATrustedSupplierNeedsToConfirmWhenTheHostTurnsAutoAcceptOff()
    {
        using var rig = await Rig.CreateAsync();
        await rig.TrustSupplierAsync();
        await rig.SupplierAutoAcceptsAsync();
        await rig.SupplierSetupAsync();

        var relation = await rig.Scenario.Db.TrustedSuppliers.SingleAsync();
        relation.AutoAcceptEnabled = false;
        await rig.Scenario.Db.SaveChangesAsync();

        var preview = await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId);
        await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal((true, ServiceRequestAutoAcceptCodes.HostOff), (preview.Target!.SupplierMustAccept, preview.Target.MustAcceptCode));
        var request = Assert.Single(await rig.RequestsAsync());
        Assert.Equal((ServiceRequestStatus.Richiesto, false), (request.Status, request.AutoAccepted));
        Assert.NotNull(request.ResponseDueAt);
    }

    [Fact]
    public async Task ATrustedSupplierBusyAtThatTime_HasToAccept()
    {
        using var rig = await Rig.CreateAsync();
        await rig.TrustSupplierAsync();
        await rig.SupplierAutoAcceptsAsync();
        await rig.Scenario.SeedAsync(ServiceRequestStatus.PresoInCarico, r =>
        {
            r.ScheduledStartUtc = CheckOutStart.AddMinutes(30);
            r.ScheduledEndUtc = CheckOutStart.AddMinutes(90);
            r.BookingId = null;
        });
        await rig.SupplierSetupAsync();

        var preview = await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal((true, ServiceRequestAutoAcceptCodes.SlotBusy), (preview.Target!.SupplierMustAccept, preview.Target.MustAcceptCode));
    }

    [Fact]
    public async Task ATrustedSupplierOutsideItsHours_HasToAccept()
    {
        using var rig = await Rig.CreateAsync();
        await rig.TrustSupplierAsync();
        await rig.SupplierAutoAcceptsAsync();
        await rig.SupplierSetupAsync(start: new TimeOnly(19, 0));

        var preview = await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId);
        await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal(ServiceRequestAutoAcceptCodes.SlotBusy, preview.Target!.MustAcceptCode);
        Assert.Equal(ServiceRequestStatus.Richiesto, Assert.Single(await rig.RequestsAsync()).Status);
    }

    [Fact]
    public async Task ACleaningWhoseTimeHasPassed_IsNeverTakenAutomatically()
    {
        using var rig = await Rig.CreateAsync();
        await rig.TrustSupplierAsync();
        await rig.SupplierAutoAcceptsAsync();
        await rig.SupplierSetupAsync();
        rig.Scenario.Clock.SetUtcNow(new DateTimeOffset(CheckOutStart.AddMinutes(20)));

        await rig.Automation.CreateForStayAsync(rig.OrgId, rig.BookingId);

        Assert.Equal(ServiceRequestStatus.Richiesto, Assert.Single(await rig.RequestsAsync()).Status);
        Assert.Equal(
            ServiceRequestAutoAcceptCodes.StartPassed,
            await rig.Scenario.Service.AgreedRequestAutoAcceptBlockerAsync(rig.OrgId, rig.Scenario.PropertyId, rig.Scenario.SupplierOrgId, CheckOutStart, 120));
    }

    [Fact]
    public async Task Preview_SaysWhatTheRunWouldRefuse()
    {
        using var rig = await Rig.CreateAsync();
        Assert.Equal(CleaningAutomationOutcome.NotConfigured, (await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId)).Outcome);

        await rig.SupplierSetupAsync();
        await rig.ChangePropertyAsync(p => p.Currency = "CHF");
        Assert.Equal(
            (CleaningAutomationOutcome.Failed, CleaningAutomationCodes.SupplierCurrencyMismatch),
            Pair(await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId)));

        await rig.ChangePropertyAsync(p => p.Currency = "EUR");
        await rig.Scenario.SetSupplierStatusAsync(SupplierStatus.Suspended);
        Assert.Equal(
            (CleaningAutomationOutcome.Failed, ServiceRequestErrorCodes.SupplierInactive),
            Pair(await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId)));

        await rig.Scenario.SetSupplierStatusAsync(SupplierStatus.Active);
        await rig.ChangePropertyAsync(p => p.City = "F205");
        Assert.Equal(
            (CleaningAutomationOutcome.Failed, ServiceRequestErrorCodes.SupplierOutsideComune),
            Pair(await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId)));

        await rig.ChangeStayAsync(b => b.Status = BookingStatus.Cancelled);
        Assert.Equal(CleaningAutomationOutcome.StayNotActive, (await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId)).Outcome);
        Assert.Equal(
            (CleaningAutomationOutcome.Failed, CleaningAutomationCodes.StayNotFound),
            Pair(await rig.Automation.PreviewForStayAsync(Guid.NewGuid(), rig.BookingId)));
        Assert.Empty(await rig.RequestsAsync());
        Assert.Empty(await rig.TodosAsync(nameof(ActivityType.CleaningDue)));
        rig.VerifyAlerts(Times.Never());
    }

    [Fact]
    public async Task Preview_OfAStaffSetup_IsRefused_AndWithTheModuleOffNothingIsRead()
    {
        using var rig = await Rig.CreateAsync();
        await rig.StaffSetupAsync();

        Assert.Equal(
            (CleaningAutomationOutcome.Failed, CleaningAutomationCodes.StaffNotSupported),
            Pair(await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId)));

        rig.Scenario.Flags.Set(FeatureFlags.Routines, false);
        Assert.Equal(CleaningAutomationOutcome.ModuleOff, (await rig.Automation.PreviewForStayAsync(rig.OrgId, rig.BookingId)).Outcome);
    }

    private static (CleaningAutomationOutcome, string?) Pair(CleaningAutomationPreview preview) => (preview.Outcome, preview.Code);
}
