using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Tests.Unit.Email;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using Stripe;
using Xunit;

namespace Casazen.Tests.Unit.GuestPortal;

public sealed class GuestHostExtraPayAfterApprovalTests : IDisposable
{
    private const string GuestAddress = "anna.ospite@guestmail.it";
    private readonly GuestPortalTestWorld _world = new();
    private readonly MovingClock _clock = new(GuestPortalTestWorld.Now);
    private readonly RecordingEmailQueue _emails = new();
    private readonly Mock<IStripeService> _stripe = new(MockBehavior.Strict);

    public GuestHostExtraPayAfterApprovalTests() => _world.Clock = _clock;

    public void Dispose() => _world.Dispose();

    [Fact]
    public async Task OrderAsync_ApprovalNeeded_HoldsNothingOnTheCard()
    {
        var (portal, service, extra) = await SetupAsync();

        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);

        Assert.Equal(GuestHostExtraStatus.Requested, order.Status);
        Assert.False(order.CardHeld);
        Assert.Null(order.PaymentDueAt);
        await Assert.ThrowsAsync<DomainConflictException>(() => service.PayAsync(portal, order.Id, default));
        _stripe.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ChangeStatusAsync_HostApproves_OpensPaymentWithDeadlineAndEmailsTheGuest()
    {
        var (portal, service, extra) = await SetupAsync();
        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);

        Assert.True(await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, order.Id, GuestHostExtraStatus.CapturePending, true, default));
        Assert.True(await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, order.Id, GuestHostExtraStatus.CapturePending, true, default));

        var saved = await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync();
        Assert.Equal(GuestHostExtraStatus.ReadyToPay, saved.Status);
        Assert.Equal(GuestPortalTestWorld.Now.UtcDateTime, saved.ApprovedAt);
        // Arrival on 2026-10-10 at 15:00 in Rome (13:00 UTC): twelve hours before it comes first.
        Assert.Equal(new DateTime(2026, 10, 10, 1, 0, 0, DateTimeKind.Utc), saved.PaymentDueAt);
        Assert.Equal(1, saved.PaymentRemindersSent);
        var email = Assert.Single(_emails.Snapshot());
        Assert.Equal((GuestAddress, EmailTemplates.Names.GuestExtraApproved), (email.To, email.Template));
        Assert.Contains("?page=extras", email.Content.HtmlBody, StringComparison.Ordinal);
        Assert.Equal(saved.PaymentDueAt, Assert.Single((await service.ListAsync(portal, default)).Orders).PaymentDueAt);
    }

    [Fact]
    public async Task PayAsync_Approved_ChargesDirectlyAndConfirmsOnlyWhenPaid()
    {
        var (portal, service, extra) = await SetupAsync();
        var order = await ApprovedAsync(portal, service, extra);
        var intent = Intent(order.Id, portal.OrgId, "requires_payment_method");
        _stripe.Setup(x => x.CreateConnectedAccountPaymentIntentAsync("acct_extra", 4500, "eur",
                It.IsAny<Dictionary<string, string>>(), $"guest-host-extra:{order.Id:N}", "Colazione in camera", default))
            .ReturnsAsync(intent);

        Assert.Equal("acct_extra", (await service.PayAsync(portal, order.Id, default)).StripeAccountId);
        Assert.Equal(GuestHostExtraStatus.ReadyToPay, (await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync()).Status);

        intent.Status = "succeeded";
        intent.AmountReceived = 4500;
        await service.ObserveAsync(intent, "acct_extra", default);

        Assert.Equal(GuestHostExtraStatus.Paid, (await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(EmailTemplates.Names.GuestExtraConfirmed, _emails.Snapshot()[^1].Template);
    }

    [Fact]
    public async Task EnforcePaymentDeadlineAsync_BeforeTheDeadline_SendsTheLastReminderOnce()
    {
        var (portal, service, extra) = await SetupAsync();
        var order = await ApprovedAsync(portal, service, extra);
        _clock.Now = new DateTimeOffset(2026, 10, 9, 23, 30, 0, TimeSpan.Zero);

        var due = Assert.Single(await service.PaymentDeadlineDueAsync(10, default));
        await service.EnforcePaymentDeadlineAsync(due.OrgId, due.OrderId, default);
        await service.EnforcePaymentDeadlineAsync(due.OrgId, due.OrderId, default);

        Assert.Equal(order.Id, due.OrderId);
        Assert.Single(_emails.Snapshot(), x => x.Template == EmailTemplates.Names.GuestExtraPaymentReminder);
        Assert.Empty(await service.PaymentDeadlineDueAsync(10, default));
    }

    [Fact]
    public async Task EnforcePaymentDeadlineAsync_Lapsed_CancelsTheIntentAndTellsTheGuest()
    {
        var (portal, service, extra) = await SetupAsync();
        var order = await ApprovedAsync(portal, service, extra);
        var intent = Intent(order.Id, portal.OrgId, "requires_payment_method");
        _stripe.Setup(x => x.CreateConnectedAccountPaymentIntentAsync("acct_extra", 4500, "eur",
                It.IsAny<Dictionary<string, string>>(), It.IsAny<string>(), It.IsAny<string>(), default))
            .ReturnsAsync(intent);
        await service.PayAsync(portal, order.Id, default);
        _stripe.Setup(x => x.GetPaymentIntentAsync(intent.Id, "acct_extra", default)).ReturnsAsync(intent);
        _stripe.Setup(x => x.CancelPaymentIntentAsync(intent.Id, "acct_extra", $"guest-host-extra-lapse:{order.Id:N}", default))
            .ReturnsAsync(intent);
        _clock.Now = new DateTimeOffset(2026, 10, 10, 1, 0, 0, TimeSpan.Zero);

        await Assert.ThrowsAsync<DomainConflictException>(() => service.PayAsync(portal, order.Id, default));
        var due = Assert.Single(await service.PaymentDeadlineDueAsync(10, default));
        await service.EnforcePaymentDeadlineAsync(due.OrgId, due.OrderId, default);

        Assert.Equal(GuestHostExtraStatus.Cancelled, (await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync()).Status);
        _stripe.Verify(x => x.CancelPaymentIntentAsync(intent.Id, "acct_extra", $"guest-host-extra-lapse:{order.Id:N}", default), Times.Once);
        Assert.Equal(EmailTemplates.Names.GuestExtraLapsed, _emails.Snapshot()[^1].Template);
    }

    [Fact]
    public async Task EnforcePaymentDeadlineAsync_PaymentAlreadySucceeded_KeepsItPaid()
    {
        var (portal, service, extra) = await SetupAsync();
        var order = await ApprovedAsync(portal, service, extra);
        var intent = Intent(order.Id, portal.OrgId, "requires_payment_method");
        _stripe.Setup(x => x.CreateConnectedAccountPaymentIntentAsync("acct_extra", 4500, "eur",
                It.IsAny<Dictionary<string, string>>(), It.IsAny<string>(), It.IsAny<string>(), default))
            .ReturnsAsync(intent);
        await service.PayAsync(portal, order.Id, default);
        var paid = Intent(order.Id, portal.OrgId, "succeeded");
        paid.AmountReceived = 4500;
        _stripe.Setup(x => x.GetPaymentIntentAsync(intent.Id, "acct_extra", default)).ReturnsAsync(paid);
        _clock.Now = new DateTimeOffset(2026, 10, 10, 2, 0, 0, TimeSpan.Zero);

        await service.EnforcePaymentDeadlineAsync(portal.OrgId, order.Id, default);

        Assert.Equal(GuestHostExtraStatus.Paid, (await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync()).Status);
        Assert.DoesNotContain(_emails.Snapshot(), x => x.Template == EmailTemplates.Names.GuestExtraLapsed);
    }

    [Fact]
    public async Task ChangeStatusAsync_HostDeclines_EmailsTheGuestWithoutTouchingStripe()
    {
        var (portal, service, extra) = await SetupAsync();
        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);

        Assert.True(await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, order.Id, GuestHostExtraStatus.Declined, true, default));

        Assert.Equal(GuestHostExtraStatus.Declined, (await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(EmailTemplates.Names.GuestExtraDeclined, Assert.Single(_emails.Snapshot()).Template);
        _stripe.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OrderAsync_FlagOff_KeepsTheCardHoldFlow()
    {
        var (portal, service, extra) = await SetupAsync(new TestFeatureFlags());

        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);

        Assert.Equal(GuestHostExtraStatus.AwaitingAuthorization, order.Status);
    }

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
            flags ?? new TestFeatureFlags(FeatureFlags.GuestExtrasPayAfterApproval), emails);
        var (extra, _) = await service.SaveAsync(portal.OrgId, portal.PropertyId, Guid.Empty, new GuestHostExtra
        {
            Name = "Colazione in camera",
            Price = 15m,
            Pricing = GuestHostExtraPricing.PerNight,
            RequiresApproval = true,
        }, true, _ => Task.FromResult(true), default);
        return (portal, service, extra!.Value);
    }

    private static async Task<GuestHostExtraOrderView> ApprovedAsync(PortalContext portal, GuestHostExtraService service, Guid extra)
    {
        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);
        await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, order.Id, GuestHostExtraStatus.CapturePending, true, default);
        return order;
    }

    private static PaymentIntent Intent(Guid orderId, Guid orgId, string status) => new()
    {
        Id = "pi_after_approval",
        ClientSecret = "pi_after_approval_secret_mock",
        Status = status,
        Currency = "eur",
        Amount = 4500,
        Metadata = new() { ["order_id"] = orderId.ToString("D"), ["org_id"] = orgId.ToString("D") },
    };

    private sealed class MovingClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
