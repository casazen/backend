using System.Security.Claims;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.Services;
using Casazen.Web.Controllers;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class ActivityTodoListTests : IAsyncLifetime
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly AppDbContext _db = HostScopeScenario.NewInMemoryDb();
    private readonly Casazen.Tests.Unit.FakeTimeProvider _clock = new(HostScopeScenario.Now);
    private HostScopeWorld _world = null!;

    public async Task InitializeAsync() => _world = await HostScopeScenario.SeedAsync(_db);

    public async Task DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task CheckInReminderLeavesTheListAsSoonAsGuestDataIsComplete()
    {
        var booking = await _db.Bookings.FirstAsync(b => b.PropertyId == _world.Granted.Id && b.Status == BookingStatus.Confirmed, Ct);
        booking.NumberOfGuests = 1;
        await _db.SaveChangesAsync(Ct);
        var stayGuests = new Mock<IStayGuestService>();
        var service = new InternalActivityService(_db, NullLogger<InternalActivityService>.Instance, _clock, stayGuests.Object);
        var reminder = await service.CreateAsync(CheckIn(_world.Granted.Id, booking.Id) with
        {
            Reason = ComplianceReasonCodes.GuestDataMissing,
        }, Ct);
        void SetGuests(IReadOnlyList<StayGuest> guests)
        {
            stayGuests.Setup(s => s.GetForBookingsAsync(It.IsAny<IReadOnlyCollection<Booking>>(), Ct))
                .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<StayGuest>> { [booking.Id] = guests });
        }

        SetGuests([]);
        Assert.Equal(reminder, Assert.Single(await service.GetPendingAsync(_world.OrgWide, Ct)).Id);
        Assert.Equal(1, await service.CountUrgentAsync(_world.OrgWide, Ct));

        var guest = new StayGuest
        {
            Type = StayGuestType.SingleGuest,
            FirstName = "Anna",
            LastName = "Rossi",
            Gender = Gender.Female,
            DateOfBirth = new DateTime(1990, 3, 10),
            BornInItaly = true,
            BirthComuneName = "Roma",
            BirthProvince = "RM",
            CitizenshipName = "Italia",
            DocumentType = GuestDocumentType.IdentityCard,
            DocumentNumber = "CA12345AB",
            DocumentIssuePlaceName = "Roma",
        };
        SetGuests([guest]);
        Assert.Empty(await service.GetPendingAsync(_world.OrgWide, Ct));
        Assert.Equal(0, await service.CountUrgentAsync(_world.OrgWide, Ct));

        guest.DocumentNumber = "INVALID";
        Assert.Empty(await service.GetPendingAsync(_world.OrgWide, Ct));
        Assert.Equal(0, await service.CountUrgentAsync(_world.OrgWide, Ct));
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task List_WhereNothingReachesAlloggiatiWeb_LeavesOutItsWork(bool real, int expected)
    {
        await Service().CreateAsync(CheckIn(_world.Granted.Id, Guid.NewGuid()), Ct);
        await Service().CreateAsync(CheckIn(_world.Granted.Id, Guid.NewGuid()) with
        {
            Type = ActivityType.AlloggiatiDeadline,
            Action = ActivityAction.UploadAlloggiatiProof,
        }, Ct);
        var controller = Controller(_world.OwnerUserId, _world.OrgWide, delivery: new Casazen.Core.Platform.OutsideDelivery(real));

        Assert.Equal(expected, Items(await controller.List(Ct)).Count);
        var count = Assert.IsType<OkObjectResult>((await controller.UrgentCount(Ct)).Result);
        Assert.Equal(expected, Assert.IsType<TodoCountDto>(count.Value).Count);
    }

    [Fact]
    public void TodoDto_KeepsTheScheduledTimeSeparateFromTheDeadline()
    {
        var scheduled = new DateTime(2026, 11, 24, 8, 0, 0, DateTimeKind.Utc);
        var deadline = scheduled.AddHours(5);
        var dto = TodoActivityDto.From(new InternalActivity
        {
            ActivityType = nameof(ActivityType.RoutineTask),
            Action = ActivityAction.ReviewBooking,
            ScheduledAt = scheduled,
            Deadline = deadline,
        });

        Assert.Equal(scheduled, dto.ScheduledAt);
        Assert.Equal(deadline, dto.DueAt);
    }

    [Fact]
    public void TodoDto_SaysTheFlowOnlyWhenItIsGivenOne()
    {
        var reminder = new InternalActivity { ActivityType = nameof(ActivityType.RoutineTask), Action = ActivityAction.ReviewBooking };

        Assert.Equal("Promemoria TEST", TodoActivityDto.From(reminder, "Promemoria TEST").FlowName);
        Assert.Null(TodoActivityDto.From(reminder).FlowName);
    }

    // What the handlers of an event raise is theirs: the run the event comes from did not raise it.
    [Fact]
    public async Task Create_InsideTheStepOfARun_KeepsTheRun_AndOnlyThatItemSaysTheFlow()
    {
        var run = await RunAsync(_world.OrgId, "Promemoria dopo una modifica TEST");
        var service = Service(new TestFeatureFlags(FeatureFlags.AgentEngine));
        Guid inside;
        using (AgentRunScope.Enter(run))
            inside = await service.CreateAsync(Reminder(), Ct);
        using (AgentRunScope.EnterAsCause(run))
            await service.CreateAsync(Reminder(), Ct);
        await service.CreateAsync(Reminder(), Ct);

        var items = await service.GetPendingAsync(_world.OrgWide, Ct);
        var flows = await service.FlowNamesAsync(_world.OrgId, items, Ct);

        Assert.Equal(3, items.Count);
        Assert.Equal((inside, "Promemoria dopo una modifica TEST"), (Assert.Single(flows).Key, flows[inside]));
        Assert.Equal([run], items.Select(item => item.AgentRunId).OfType<Guid>());
    }

    [Fact]
    public async Task FlowNames_RunOfAnotherOrganizationOrGone_OrFlowsOff_SayNothing()
    {
        var theirs = await RunAsync(_world.OtherOrgId, "Flusso di altri TEST");
        var mine = await RunAsync(_world.OrgId, "Flusso mio TEST");
        var service = Service(new TestFeatureFlags(FeatureFlags.AgentEngine));
        foreach (var run in new[] { theirs, Guid.NewGuid(), mine })
        {
            using (AgentRunScope.Enter(run))
                await service.CreateAsync(Reminder(), Ct);
        }

        var items = await service.GetPendingAsync(_world.OrgWide, Ct);

        Assert.Equal(["Flusso mio TEST"], (await service.FlowNamesAsync(_world.OrgId, items, Ct)).Values);
        Assert.Empty(await Service().FlowNamesAsync(_world.OrgId, items, Ct));
        Assert.Empty(await Service(new TestFeatureFlags()).FlowNamesAsync(_world.OrgId, items, Ct));
    }

    [Fact]
    public async Task DashboardExcludesRoutineRemindersBeforeThePageLimitAndUrgentCount()
    {
        var service = Service();
        for (var i = 0; i < TodoLimits.MaxPendingItems; i++)
            await service.CreateAsync(CheckIn(_world.Granted.Id, Guid.NewGuid()) with
            {
                Type = ActivityType.RoutineTask,
                Action = ActivityAction.ReviewBooking,
                Urgency = ActivityUrgency.High,
            }, Ct);
        var manual = await service.CreateAsync(CheckIn(_world.Granted.Id, Guid.NewGuid()) with { Urgency = ActivityUrgency.Low }, Ct);

        var controller = Controller(_world.OwnerUserId, _world.OrgWide);
        Assert.Equal(manual, Assert.Single(Items(await controller.List(Ct, excludeRoutineTasks: true))).Id);
        Assert.DoesNotContain(Items(await controller.List(Ct)), item => item.Id == manual);
        var count = Assert.IsType<OkObjectResult>((await controller.UrgentCount(Ct, excludeRoutineTasks: true)).Result);
        Assert.Equal(0, Assert.IsType<TodoCountDto>(count.Value).Count);
        Assert.Equal(TodoLimits.MaxPendingItems, await service.CountUrgentAsync(_world.OrgWide, Ct));
    }

    /// <summary>
    /// Proof (permission, privacy; ADR-026-R2, R3): through <c>GET /api/me/activities</c> the collaborator «Solo alcuni» sees
    /// only the item of the property it was given, never the item of the property it was not given, the organization-level item
    /// or another org's; the owner sees the whole org and never another org's; neither answer carries the person the item is
    /// for, a rate or a note, and the collaborator cannot close an item it does not see.
    /// </summary>
    [Fact]
    public async Task Activity_HostScope_Filtering_Test()
    {
        var service = Service();
        var onGranted = await service.CreateAsync(CheckIn(_world.Granted.Id, Guid.NewGuid()) with { ForUserId = _world.CollaboratorId }, Ct);
        var onHidden = await service.CreateAsync(CheckIn(_world.Hidden.Id, Guid.NewGuid()), Ct);
        var ofTheOtherOrg = await service.CreateAsync(CheckIn(_world.OtherOrgProperty.Id, Guid.NewGuid()), Ct);
        var orgLevel = await service.CreateAsync(
            new CreateTodoRequest
            {
                Type = ActivityType.ReconnectChannelManager,
                Action = ActivityAction.ReconnectChannel,
                EntityType = "ChannelConnection",
                EntityId = Guid.NewGuid(),
                Urgency = ActivityUrgency.High,
                OrgId = _world.OrgId,
                Reason = "channel_disconnected",
                ForUserId = _world.OwnerUserId,
            },
            Ct);

        await service.CreateActivityAsync(
            _world.Granted.Id, _world.CollaboratorId, "Cleaning", HostScopeScenario.Now.UtcDateTime, 40m, notes: "Chiavi dal vicino");

        var collaborator = Controller(_world.CollaboratorId, _world.Restricted);
        var collaboratorItems = Items(await collaborator.List(Ct));
        Assert.Equal([onGranted], collaboratorItems.Select(i => i.Id));

        var owner = Controller(_world.OwnerUserId, _world.OrgWide);
        var ownerItems = Items(await owner.List(Ct));
        Assert.Equal(new[] { onGranted, onHidden, orgLevel }.Order(), ownerItems.Select(i => i.Id).Order());
        Assert.DoesNotContain(ofTheOtherOrg, ownerItems.Select(i => i.Id));

        foreach (var answer in new[] { collaboratorItems, ownerItems })
        {
            var json = JsonSerializer.Serialize(answer, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            foreach (var staffField in new[] { "staffUserId", "internalRate", "notes", "rechargeToOwner", "createdByUserId", "closedBy" })
                Assert.DoesNotContain($"\"{staffField}\"", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(_world.CollaboratorId, json, StringComparison.Ordinal);
            Assert.DoesNotContain(_world.OwnerUserId, json, StringComparison.Ordinal);
            Assert.DoesNotContain("Chiavi dal vicino", json, StringComparison.Ordinal);
        }

        await Assert.ThrowsAsync<NotFoundException>(() => collaborator.Close(onHidden, Ct));
        await Assert.ThrowsAsync<NotFoundException>(() => collaborator.Close(orgLevel, Ct));
        var refused = await Assert.ThrowsAsync<DomainConflictException>(() => collaborator.Close(onGranted, Ct));
        Assert.Equal(InternalActivityErrors.ManagedAutomatically, refused.Code);
        Assert.Single(Items(await collaborator.List(Ct)));
        Assert.Equal(3, Items(await owner.List(Ct)).Count);
        Assert.Null((await _db.InternalActivities.SingleAsync(a => a.Id == onGranted)).CompletedAt);

        // A legacy client retrying a task already settled by the real process remains idempotent.
        await service.CloseAsync(onGranted, InternalActivity.ClosedBySystem, Ct);
        Assert.IsType<NoContentResult>(await collaborator.Close(onGranted, Ct));
        Assert.Equal(InternalActivity.ClosedBySystem, (await _db.InternalActivities.SingleAsync(a => a.Id == onGranted)).ClosedBy);
    }

    [Fact]
    public async Task CreateAsync_TheOrgOfAnItemIsTheOrgOfItsProperty_NeverTheOneOfTheRequest()
    {
        var service = Service();

        var id = await service.CreateAsync(CheckIn(_world.Granted.Id, Guid.NewGuid()), Ct);
        Assert.Equal(_world.OrgId, (await _db.InternalActivities.AsNoTracking().SingleAsync(a => a.Id == id)).OrgId);

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.CreateAsync(CheckIn(_world.Granted.Id, Guid.NewGuid()) with { OrgId = _world.OtherOrgId }, Ct));
        await Assert.ThrowsAsync<ArgumentException>(
            () => service.CreateAsync(CheckIn(_world.Granted.Id, Guid.NewGuid()) with { PropertyId = null }, Ct));
        Assert.Equal(1, await _db.InternalActivities.CountAsync(a => a.Action != null));
    }

    [Fact]
    public async Task AutoClose_CheckInCompleted_ClosesTheCheckInItemOfThatBookingOnce_AndKeepsTheClosedRow()
    {
        var service = Service();
        var bookingId = Guid.NewGuid();
        var item = await service.CreateAsync(CheckIn(_world.Granted.Id, bookingId), Ct);
        Assert.Equal(item, await service.CreateAsync(CheckIn(_world.Granted.Id, bookingId), Ct));
        var otherBooking = await service.CreateAsync(CheckIn(_world.Granted.Id, Guid.NewGuid()), Ct);
        var checkOut = await service.CreateAsync(
            CheckIn(_world.Granted.Id, bookingId) with { Type = ActivityType.CheckOutPending, Action = ActivityAction.CompleteCheckOut },
            Ct);

        var handler = new ActivityAutoCloseHandler(_db, service, NullLogger<ActivityAutoCloseHandler>.Instance);
        var checkedIn = new DomainEvent(
            Guid.NewGuid(), _world.OrgId, DomainEventType.CheckInCompleted, bookingId, HostScopeScenario.Now.UtcDateTime, "{}");
        await handler.HandleAsync(checkedIn, Ct);

        _clock.Advance(TimeSpan.FromHours(1));
        await handler.HandleAsync(checkedIn, Ct);
        await service.CloseAsync(item, "auth0|someone-else", Ct);

        _db.ChangeTracker.Clear();
        var closed = await _db.InternalActivities.AsNoTracking().SingleAsync(a => a.Id == item);
        Assert.Equal(InternalActivity.StatusCompleted, closed.Status);
        Assert.Equal(HostScopeScenario.Now.UtcDateTime, closed.CompletedAt);
        Assert.Equal(InternalActivity.ClosedBySystem, closed.ClosedBy);

        var open = await service.GetPendingAsync(_world.OrgWide, Ct);
        Assert.Equal(new[] { otherBooking, checkOut }.Order(), open.Select(a => a.Id).Order());
        Assert.NotEqual(item, await service.CreateAsync(CheckIn(_world.Granted.Id, bookingId), Ct));
    }

    [Fact]
    public async Task RaiseUrgency_RaisesAnOpenItem_NeverLowersItNorMovesItsDeadlineLater_AndLeavesAClosedOrUnknownOneAlone()
    {
        var service = Service();
        var now = HostScopeScenario.Now.UtcDateTime;
        var item = await service.CreateAsync(CheckIn(_world.Granted.Id, Guid.NewGuid()) with { Urgency = ActivityUrgency.Medium, Reason = "first" }, Ct);

        Assert.False(await service.RaiseUrgencyAsync(item, ActivityUrgency.Low, now.AddDays(2), "later", Ct));
        Assert.True(await service.RaiseUrgencyAsync(item, ActivityUrgency.High, now.AddHours(1), "second", Ct));
        Assert.False(await service.RaiseUrgencyAsync(item, ActivityUrgency.High, now.AddHours(1), "second", Ct));
        Assert.False(await service.RaiseUrgencyAsync(item, ActivityUrgency.Medium, now.AddDays(1), "third", Ct));

        _db.ChangeTracker.Clear();
        var raised = await _db.InternalActivities.AsNoTracking().SingleAsync(a => a.Id == item);
        Assert.Equal((ActivityUrgency.High, now.AddHours(1), now.AddHours(1), "second"), (raised.Urgency, raised.Deadline, raised.ScheduledAt, raised.Reason));

        await service.CloseAsync(item, InternalActivity.ClosedBySystem, Ct);
        Assert.False(await service.RaiseUrgencyAsync(item, ActivityUrgency.High, now, "fourth", Ct));
        Assert.False(await service.RaiseUrgencyAsync(Guid.NewGuid(), ActivityUrgency.High, now, null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => service.RaiseUrgencyAsync(item, (ActivityUrgency)99, null, null, Ct));
    }

    [Fact]
    public async Task ImportedListing_OnlyPersistedActivationCompletesTheReminder_WithinTheCallersScope()
    {
        var service = Service();
        async Task<Guid> Imported(Property property) => await service.CreateAsync(new CreateTodoRequest
        {
            Type = ActivityType.CheckImportedListing,
            Action = ActivityAction.CheckImportedListing,
            EntityType = "Property",
            EntityId = property.Id,
            PropertyId = property.Id,
            Urgency = ActivityUrgency.Medium,
        }, Ct);
        var own = await Imported(_world.Granted);
        var hidden = await Imported(_world.Hidden);
        var foreign = await Imported(_world.OtherOrgProperty);
        var grantedProperty = await _db.Properties.SingleAsync(p => p.Id == _world.Granted.Id);
        var hiddenProperty = await _db.Properties.SingleAsync(p => p.Id == _world.Hidden.Id);
        var foreignProperty = await _db.Properties.SingleAsync(p => p.Id == _world.OtherOrgProperty.Id);
        grantedProperty.IsActive = false;
        hiddenProperty.IsActive = true;
        foreignProperty.IsActive = true;
        await _db.SaveChangesAsync(Ct);
        var reconciler = new ImportedListingTodoReconciler(_db, service);
        var onboarding = new OnboardingTodoReconciler(_db, Mock.Of<IOnboardingPlanService>(), Mock.Of<IOnboardingFlowStatusService>(), service);
        var controller = Controller(_world.CollaboratorId, _world.Restricted, onboarding, reconciler);

        Assert.Single(Items(await controller.List(Ct)));
        Assert.Null((await _db.InternalActivities.SingleAsync(a => a.Id == own)).CompletedAt);

        grantedProperty.IsActive = true;
        await _db.SaveChangesAsync(Ct);
        Assert.Empty(Items(await controller.List(Ct)));
        _clock.Advance(TimeSpan.FromHours(1));
        var count = Assert.IsType<OkObjectResult>((await controller.UrgentCount(Ct)).Result);
        Assert.Equal(0, Assert.IsType<TodoCountDto>(count.Value).Count);

        var closed = await _db.InternalActivities.SingleAsync(a => a.Id == own);
        Assert.Equal(InternalActivity.ClosedBySystem, closed.ClosedBy);
        Assert.Equal(HostScopeScenario.Now.UtcDateTime, closed.CompletedAt);
        Assert.Null((await _db.InternalActivities.SingleAsync(a => a.Id == hidden)).CompletedAt);
        Assert.Null((await _db.InternalActivities.SingleAsync(a => a.Id == foreign)).CompletedAt);
    }

    private InternalActivityService Service(IFeatureFlags? flags = null) => new(_db, NullLogger<InternalActivityService>.Instance, _clock, flags: flags);

    private CreateTodoRequest Reminder() => CheckIn(_world.Granted.Id, Guid.NewGuid()) with { Type = ActivityType.RoutineTask, Action = ActivityAction.ReviewBooking };

    private async Task<Guid> RunAsync(Guid orgId, string flowName)
    {
        var flow = new AgentFlow { OrgId = orgId, Name = flowName, NormalizedName = AgentFlow.NormalizeName(flowName) };
        var run = new AgentRun { OrgId = orgId, FlowId = flow.Id, TriggerKey = $"test:{Guid.NewGuid():N}" };
        _db.AgentFlows.Add(flow);
        _db.AgentRuns.Add(run);
        await _db.SaveChangesAsync(Ct);
        return run.Id;
    }

    private static CreateTodoRequest CheckIn(Guid propertyId, Guid bookingId) => new()
    {
        Type = ActivityType.CheckInPending,
        Action = ActivityAction.StartCheckIn,
        EntityType = InternalActivity.BookingEntityType,
        EntityId = bookingId,
        Urgency = ActivityUrgency.High,
        PropertyId = propertyId,
        Deadline = HostScopeScenario.Now.UtcDateTime.AddDays(1),
    };

    private ActivitiesController Controller(
        string userId,
        HostScope scope,
        OnboardingTodoReconciler? onboarding = null,
        ImportedListingTodoReconciler? importedListings = null,
        Casazen.Core.Platform.OutsideDelivery? delivery = null)
    {
        var orgContext = new Mock<IOrgContextResolver>();
        orgContext.Setup(o => o.GetOrProvisionOrgIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_world.OrgId);
        var scopes = new Mock<IHostScopeResolver>();
        scopes.Setup(s => s.ResolveAsync(userId, It.IsAny<IReadOnlySet<string>>(), _world.OrgId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(scope);

        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId)], "test")),
        };
        return new ActivitiesController(Service(), scopes.Object, orgContext.Object, onboarding, importedListings, delivery: delivery)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    private static List<TodoActivityDto> Items(ActionResult<IReadOnlyList<TodoActivityDto>> result)
    {
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        return Assert.IsAssignableFrom<IEnumerable<TodoActivityDto>>(ok.Value).ToList();
    }
}
