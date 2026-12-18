using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Infrastructure.GuestPortal.Events;
using Casazen.Infrastructure.GuestPortal.Jobs;
using Casazen.Infrastructure.GuestPortal.Services;
using Casazen.Tests.Unit.Email;
using Casazen.Tests.Unit.Services;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using Stripe;
using Xunit;

namespace Casazen.Tests.Unit.GuestPortal;

public sealed class GuestExtraRequestInboxTests : IDisposable
{
    private const string GuestAddress = "anna.ospite@guestmail.it";
    private const string HostId = "auth0|host-inbox";
    private const string HostAddress = "host@example.com";
    private readonly GuestPortalTestWorld _world = new();
    private readonly MovingClock _clock = new(GuestPortalTestWorld.Now);
    private readonly RecordingEmailQueue _emails = new();
    private readonly Mock<IStripeService> _stripe = new(MockBehavior.Strict);
    private readonly Mock<IBackgroundJobClient> _jobs = new();
    private readonly Mock<INotificationPreferenceService> _preferences = new();
    private readonly Mock<IPushNotificationService> _push = new();
    private readonly Mock<IAlertRouter> _alerts = new();
    private readonly List<(GuestExtraHostNotice Notice, Guid OrderId)> _raised = [];

    public GuestExtraRequestInboxTests()
    {
        _world.Clock = _clock;
        _jobs.Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) =>
            {
                if (job.Method.Name == nameof(GuestExtraHostAlertJob.NotifyAsync))
                    _raised.Add(((GuestExtraHostNotice)job.Args[2]!, (Guid)job.Args[1]!));
            })
            .Returns("job");
        _push.Setup(x => x.Enqueue(It.IsAny<string>(), It.IsAny<PushAudience>(), It.IsAny<PushNotificationPayload>())).Returns(true);
    }

    public void Dispose() => _world.Dispose();

    [Fact]
    public async Task OrderAsync_ApprovalNeeded_KeepsTheNoteAndTellsTheHost()
    {
        var (portal, service, extra) = await SetupAsync();

        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default, "  Arriviamo alle 10  ");

        var saved = await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync();
        Assert.True(saved.NeedsApproval);
        Assert.Equal("Arriviamo alle 10", saved.GuestNote);
        // Arrival on 2026-10-10 at 15:00 in Rome.
        Assert.Equal(new DateTime(2026, 10, 10, 13, 0, 0, DateTimeKind.Utc), saved.ServiceStartsAt);
        Assert.Equal([(GuestExtraHostNotice.Requested, order.Id)], _raised);
    }

    [Fact]
    public async Task OrderAsync_InboxOff_DropsTheNoteAndTellsNobody()
    {
        var (portal, service, extra) = await SetupAsync(new TestFeatureFlags(FeatureFlags.GuestExtrasPayAfterApproval));

        await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default, "Nota");

        Assert.Null((await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync()).GuestNote);
        Assert.Empty(_raised);
    }

    [Fact]
    public async Task ListAsync_SplitsRequestsByTabWithCounts()
    {
        var (portal, service, extra) = await SetupAsync();
        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default, "Nota");
        var inbox = Inbox(service);
        var scope = new HostScope(portal.OrgId);

        var (todo, counts) = await inbox.ListAsync(scope, GuestExtraRequestTab.Todo, null, default);

        var item = Assert.Single(todo);
        Assert.Equal((order.Id, "todo", "Requested", "Anna Ospite", "Anna"), (item.Id, item.Tab, item.Status, item.GuestName, item.GuestFirstName));
        Assert.Equal(("2026-10-10", "2026-10-13", 3, "Nota"), (item.CheckIn, item.CheckOut, item.Guests, item.GuestNote));
        Assert.Equal(new GuestExtraRequestCounts(1, 0, 0, 0), counts);
        Assert.Equal(1, await inbox.PendingAsync(scope, default));
        Assert.Null(item.HostRemindedAt);

        await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, order.Id, GuestHostExtraStatus.CapturePending, true, default);
        var (pay, after) = await inbox.ListAsync(scope, GuestExtraRequestTab.Pay, null, default);

        Assert.True(Assert.Single(pay).CanWithdraw);
        Assert.Equal(new GuestExtraRequestCounts(0, 1, 0, 0), after);
        Assert.Empty((await inbox.ListAsync(new HostScope(Guid.NewGuid()), GuestExtraRequestTab.Pay, null, default)).Items);
    }

    [Fact]
    public async Task ChangeStatusAsync_DeclineWithReason_ClosesItAndTellsTheGuestWhy()
    {
        var (portal, service, extra) = await SetupAsync();
        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);

        await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, order.Id, GuestHostExtraStatus.Declined, true, default,
            declineReason: GuestExtraDeclineReason.NotReady, declineMessage: "  La casa è ancora in pulizia  ");

        var saved = await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync();
        Assert.Equal((GuestExtraClosedReason.Declined, GuestExtraDeclineReason.NotReady, "La casa è ancora in pulizia"),
            (saved.ClosedReason, saved.DeclineReason, saved.DeclineMessage));
        var email = Assert.Single(_emails.Snapshot());
        Assert.Equal(EmailTemplates.Names.GuestExtraDeclined, email.Template);
        Assert.Contains("La casa è ancora in pulizia", email.Content.HtmlBody, StringComparison.Ordinal);
        var view = await Inbox(service).GetAsync(new HostScope(portal.OrgId), order.Id, default);
        Assert.Equal(("closed", "Declined", "NotReady"), (view!.Tab, view.ClosedReason, view.DeclineReason));
    }

    [Fact]
    public async Task WithdrawApprovalAsync_NotPaidYet_GoesBackToDecideAndTellsTheGuest()
    {
        var (portal, service, extra) = await SetupAsync();
        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);
        await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, order.Id, GuestHostExtraStatus.CapturePending, true, default);

        Assert.True(await service.WithdrawApprovalAsync(portal.OrgId, portal.BookingId, order.Id, default));

        var saved = await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync();
        Assert.Equal(GuestHostExtraStatus.Requested, saved.Status);
        Assert.Null(saved.ApprovedAt);
        Assert.Null(saved.PaymentDueAt);
        Assert.Equal(EmailTemplates.Names.GuestExtraWithdrawn, _emails.Snapshot()[^1].Template);
    }

    [Fact]
    public async Task WithdrawApprovalAsync_GuestStartedPaying_IsRefused()
    {
        var (portal, service, extra) = await SetupAsync();
        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);
        await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, order.Id, GuestHostExtraStatus.CapturePending, true, default);
        _stripe.Setup(x => x.CreateConnectedAccountPaymentIntentAsync("acct_extra", 4500, "eur",
                It.IsAny<Dictionary<string, string>>(), It.IsAny<string>(), It.IsAny<string>(), default))
            .ReturnsAsync(new PaymentIntent { Id = "pi_inbox", ClientSecret = "s", Status = "requires_payment_method", Currency = "eur", Amount = 4500 });
        await service.PayAsync(portal, order.Id, default);

        await Assert.ThrowsAsync<DomainConflictException>(() => service.WithdrawApprovalAsync(portal.OrgId, portal.BookingId, order.Id, default));
    }

    [Fact]
    public async Task FollowUpRequestAsync_UndecidedAfterTwelveHours_RemindsTheHostOnce()
    {
        var (portal, service, extra) = await SetupAsync();
        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);
        _clock.Now = GuestPortalTestWorld.Now.AddHours(11);
        Assert.Empty(await service.RequestFollowUpDueAsync(10, default));

        _clock.Now = GuestPortalTestWorld.Now.AddHours(12);
        var due = Assert.Single(await service.RequestFollowUpDueAsync(10, default));
        await service.FollowUpRequestAsync(due.OrgId, due.OrderId, default);
        await service.FollowUpRequestAsync(due.OrgId, due.OrderId, default);

        Assert.Equal([(GuestExtraHostNotice.Requested, order.Id), (GuestExtraHostNotice.Reminder, order.Id)], _raised);
        var view = await new GuestExtraRequestInbox(_world.Db, new TestFeatureFlags(FeatureFlags.GuestExtraRequestInbox), service)
            .GetAsync(new HostScope(portal.OrgId), order.Id, default);
        Assert.Equal(_clock.Now.UtcDateTime, view!.HostRemindedAt);
        Assert.Empty(await service.RequestFollowUpDueAsync(10, default));
    }

    [Fact]
    public async Task FollowUpRequestAsync_ServiceTimeReached_ClosesItWithoutChargingTheGuest()
    {
        var (portal, service, extra) = await SetupAsync();
        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);
        _clock.Now = new DateTimeOffset(2026, 10, 10, 13, 0, 0, TimeSpan.Zero);

        var due = Assert.Single(await service.RequestFollowUpDueAsync(10, default));
        await service.FollowUpRequestAsync(due.OrgId, due.OrderId, default);

        var saved = await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync();
        Assert.Equal((GuestHostExtraStatus.Cancelled, GuestExtraClosedReason.NotDecided), (saved.Status, saved.ClosedReason));
        Assert.Equal(EmailTemplates.Names.GuestExtraNotConfirmed, Assert.Single(_emails.Snapshot()).Template);
        Assert.Contains((GuestExtraHostNotice.Expired, order.Id), _raised);
        _stripe.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnforcePaymentDeadlineAsync_Lapsed_RecordsWhyAndTellsTheHost()
    {
        var (portal, service, extra) = await SetupAsync();
        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);
        await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, order.Id, GuestHostExtraStatus.CapturePending, true, default);
        _clock.Now = new DateTimeOffset(2026, 10, 10, 1, 0, 0, TimeSpan.Zero);

        await service.EnforcePaymentDeadlineAsync(portal.OrgId, order.Id, default);

        Assert.Equal(GuestExtraClosedReason.PaymentLapsed, (await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync()).ClosedReason);
        Assert.Contains((GuestExtraHostNotice.Lapsed, order.Id), _raised);
    }

    [Fact]
    public async Task NotifyAsync_NewRequest_WritesBellPopupPushAndEmailWithoutTheGuestOnTheLockScreen()
    {
        var (portal, service, extra) = await SetupAsync();
        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default, "Nota");
        _preferences.Setup(x => x.ResolveAsync(It.Is<NotificationEventContext>(c => c.EventType == NotificationEventType.GuestExtraRequest), default))
            .ReturnsAsync([new NotificationRecipient(HostId, HostAddress,
                NotificationChannels.CounterOnly | NotificationChannels.MobilePush | NotificationChannels.Email, NotificationChannels.None, null)]);
        PushNotificationPayload? pushed = null;
        _push.Setup(x => x.Enqueue(It.IsAny<string>(), It.IsAny<PushAudience>(), It.IsAny<PushNotificationPayload>()))
            .Callback<string, PushAudience, PushNotificationPayload>((_, _, payload) => pushed = payload).Returns(true);
        var alerts = Alerts();

        await alerts.NotifyAsync(portal.OrgId, order.Id, GuestExtraHostNotice.Requested, default);
        await alerts.NotifyAsync(portal.OrgId, order.Id, GuestExtraHostNotice.Requested, default);

        var bell = Assert.Single(await _world.Db.InAppNotifications.AsNoTracking().ToListAsync());
        Assert.Equal((PushTypes.GuestExtraRequested, order.Id, HostId), (bell.Type, bell.EntityId, bell.UserId));
        _alerts.Verify(x => x.RouteAlertAsync(AlertType.GuestExtraRequest, order.Id, GuestExtraHostAlerts.PopupEntityType, HostId,
            AlertUrgency.High, It.IsAny<DateTime?>(), default), Times.Exactly(2));
        Assert.NotNull(pushed);
        Assert.Equal(($"/guest-requests/{order.Id}", PushTypes.GuestExtraRequested), (pushed!.Route, pushed.Type));
        Assert.DoesNotContain("Anna", pushed.Body, StringComparison.Ordinal);
        var email = Assert.Single(_emails.Snapshot(), x => x.Template == EmailTemplates.Names.HostGuestExtraRequest);
        Assert.Equal(HostAddress, email.To);
        Assert.Contains($"guest-requests?request={order.Id}&amp;action=approve", email.Content.HtmlBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotifyAsync_AlreadyDecided_TellsNobody()
    {
        var (portal, service, extra) = await SetupAsync();
        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);
        await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, order.Id, GuestHostExtraStatus.Declined, true, default);

        await Alerts().NotifyAsync(portal.OrgId, order.Id, GuestExtraHostNotice.Requested, default);

        _preferences.VerifyNoOtherCalls();
        Assert.Empty(await _world.Db.InAppNotifications.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task PrepareCheckoutAsync_PayAfterApproval_AsksForFreeAndTellsTheHostOnceTheBookingIsConfirmed()
    {
        var (portal, service, extra) = await SetupAsync();
        var booking = await SetBookingStatusAsync(BookingStatus.Pending);
        var property = await _world.Db.Properties.AsNoTracking().SingleAsync(x => x.Id == booking.PropertyId);

        await service.PrepareCheckoutAsync(booking, property, [new DirectCheckoutExtra(extra, 1, 45m)], default);
        await _world.Db.SaveChangesAsync();
        _world.Db.ChangeTracker.Clear();

        var order = await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync();
        Assert.Equal((GuestHostExtraStatus.Requested, (string?)null), (order.Status, order.StripeIntentId));
        var inbox = Inbox(service);
        var scope = new HostScope(portal.OrgId);
        Assert.Equal(0, await inbox.PendingAsync(scope, default));
        _clock.Now = GuestPortalTestWorld.Now.AddHours(12);
        Assert.Empty(await service.RequestFollowUpDueAsync(10, default));
        var handler = new GuestExtraCheckoutRequestHandler(_world.Db,
            new TestFeatureFlags(FeatureFlags.GuestExtrasPayAfterApproval, FeatureFlags.GuestExtraRequestInbox), Alerts());
        var confirmedEvent = new DomainEvent(Guid.NewGuid(), portal.OrgId, DomainEventType.BookingConfirmed, booking.Id, _clock.Now.UtcDateTime, "{}");
        await handler.HandleAsync(confirmedEvent, default);
        Assert.Empty(_raised);

        await SetBookingStatusAsync(BookingStatus.Confirmed);
        await handler.HandleAsync(confirmedEvent, default);

        Assert.Equal([(GuestExtraHostNotice.Requested, order.Id)], _raised);
        Assert.Equal(1, await inbox.PendingAsync(scope, default));
        Assert.True(await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, order.Id, GuestHostExtraStatus.CapturePending, true, default));
        var approved = await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync();
        Assert.Equal(GuestHostExtraStatus.ReadyToPay, approved.Status);
        Assert.NotNull(approved.PaymentDueAt);
        _stripe.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PrepareCheckoutAsync_PayAfterApprovalOff_StillAsksForTheCard()
    {
        var (_, service, extra) = await SetupAsync(new TestFeatureFlags(FeatureFlags.GuestExtraRequestInbox));
        var booking = await SetBookingStatusAsync(BookingStatus.Pending);
        var property = await _world.Db.Properties.AsNoTracking().SingleAsync(x => x.Id == booking.PropertyId);

        await service.PrepareCheckoutAsync(booking, property, [new DirectCheckoutExtra(extra, 1, 45m)], default);
        await _world.Db.SaveChangesAsync();

        Assert.Equal(GuestHostExtraStatus.AwaitingAuthorization, (await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync()).Status);
    }

    private async Task<Booking> SetBookingStatusAsync(BookingStatus status)
    {
        var booking = await _world.Db.Bookings.SingleAsync(x => x.Id == _world.Booking.Id);
        booking.Status = status;
        await _world.Db.SaveChangesAsync();
        _world.Db.ChangeTracker.Clear();
        return await _world.Db.Bookings.AsNoTracking().SingleAsync(x => x.Id == _world.Booking.Id);
    }

    private GuestExtraHostAlerts Alerts() => new(_world.Db, _preferences.Object, _push.Object, _emails,
        Mock.Of<IInAppNotificationPublisher>(), _alerts.Object, _jobs.Object, _world.SiteLinks, _clock,
        _world.Logs.CreateLogger<GuestExtraHostAlerts>());

    private GuestExtraRequestInbox Inbox(GuestHostExtraService service) =>
        new(_world.Db, new TestFeatureFlags(FeatureFlags.GuestExtrasPayAfterApproval, FeatureFlags.GuestExtraRequestInbox), service);

    private async Task<(PortalContext Portal, GuestHostExtraService Service, Guid Extra)> SetupAsync(IFeatureFlags? flags = null)
    {
        _world.Org.ConnectChargesEnabled = true;
        _world.Org.StripeConnectedAccountId = "acct_extra";
        _world.Db.Orgs.Update(_world.Org);
        var guest = await _world.Db.Guests.SingleAsync();
        guest.Email = GuestAddress;
        await _world.Db.SaveChangesAsync();
        _world.Db.ChangeTracker.Clear();
        var portal = await _world.ContextAsync();

        var emails = new GuestHostExtraEmails(_world.Db, _world.LinkService(), _emails, _world.Logs.CreateLogger<GuestHostExtraEmails>());
        var service = new GuestHostExtraService(_world.Db, _stripe.Object,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Stripe:PublishableKey"] = "pk_test_mock" }).Build(),
            [], _clock, _world.Logs.CreateLogger<GuestHostExtraService>(),
            flags ?? new TestFeatureFlags(FeatureFlags.GuestExtrasPayAfterApproval, FeatureFlags.GuestExtraRequestInbox), emails, Alerts());
        var (extra, _) = await service.SaveAsync(portal.OrgId, portal.PropertyId, Guid.Empty, new GuestHostExtra
        {
            Name = "Colazione in camera",
            Price = 15m,
            Pricing = GuestHostExtraPricing.PerNight,
            RequiresApproval = true,
        }, true, _ => Task.FromResult(true), default);
        return (portal, service, extra!.Value);
    }

    private sealed class MovingClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
