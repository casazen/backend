using Casazen.Core.Features;
using Casazen.Tests.Unit.Services;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.GuestPortal;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Web.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using Stripe;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;
using Xunit;

namespace Casazen.Tests.Unit.GuestPortal;

public sealed class GuestHostExtraTests
{
    [Theory]
    [InlineData("pk_live_fixture", "sk_live_fixture")]
    [InlineData("pk_test_fixture", "sk_live_fixture")]
    [InlineData("pk_test_fixture", null)]
    public async Task CheckoutExtrasAreUnavailableOutsideStripeTestMode(string publishable, string? secret)
    {
        using var world = new GuestPortalTestWorld();
        var portal = await OpenAsync(world);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stripe:PublishableKey"] = publishable,
            ["Stripe:SecretKey"] = secret
        }).Build();
        var service = new GuestHostExtraService(world.Db, new Mock<IStripeService>(MockBehavior.Strict).Object,
            config, [], world.Clock, world.Logs.CreateLogger<GuestHostExtraService>());
        var (id, _) = await service.SaveAsync(portal.OrgId, portal.PropertyId, Guid.Empty,
            new GuestHostExtra { Name = "Kit", Price = 5m }, true, _ => Task.FromResult(true), default);
        Assert.Empty(await service.CheckoutOffersAsync(world.Property, world.Booking.CheckInDate, world.Booking.CheckOutDate, 2, "en", default));
        await Assert.ThrowsAsync<DomainConflictException>(() => service.LockCheckoutAsync([new(id!.Value, 1, 5m)], default));
    }

    [Fact]
    public void PriceValidationUsesTheSameDecimalRangeInItalian()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("it-IT");
            var priceParameter = typeof(GuestHostExtrasController.ExtraInput).GetConstructors().Single()
                .GetParameters().Single(parameter => parameter.Name == "Price");
            var range = priceParameter.GetCustomAttribute<RangeAttribute>()!;

            Assert.True(range.IsValid(0.50m));
            Assert.True(range.IsValid(15.25m));
            Assert.True(range.IsValid(10000m));
            Assert.False(range.IsValid(0.49m));
            Assert.False(range.IsValid(10000.01m));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApprovalGatesConnectedPaymentAndMatchingWebhookAllowsFulfilment(bool earlyCheckIn)
    {
        using var world = new GuestPortalTestWorld();
        var portal = await OpenAsync(world);
        var stripe = new Mock<IStripeService>(MockBehavior.Strict);
        var service = earlyCheckIn
            ? new GuestHostExtraService(world.Db, stripe.Object,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Stripe:PublishableKey"] = "pk_test_mock" }).Build(),
                [], world.Clock, world.Logs.CreateLogger<GuestHostExtraService>(), new TestFeatureFlags(FeatureFlags.BookingFlowAgreedTimes))
            : Service(world, stripe);
        var (extra, _) = await service.SaveAsync(portal.OrgId, portal.PropertyId, Guid.Empty, new GuestHostExtra
        {
            Name = "Culla e kit bimbo",
            Calendar = earlyCheckIn ? GuestHostExtraCalendar.EarlyCheckIn : GuestHostExtraCalendar.None,
            Price = 15m,
            RequiresApproval = true,
            Pricing = GuestHostExtraPricing.PerNight,
            Inventory = 1
        }, true, _ => Task.FromResult(true), default);

        var host = await world.Db.Orgs.SingleAsync(org => org.Id == portal.OrgId);
        host.SubscriptionStatus = SubscriptionStatus.None;
        world.Db.Orgs.Add(CommercialTestWorkspace.Create(Guid.NewGuid()));
        await world.Db.SaveChangesAsync();
        var requestId = Guid.NewGuid();
        Assert.Empty((await service.ListAsync(portal, default)).Offers);
        await Assert.ThrowsAsync<DomainConflictException>(() => service.OrderAsync(portal, extra!.Value, 1, requestId, default));
        Assert.False(await world.Db.GuestHostExtraOrders.AnyAsync());

        host.PlanTier = PlanTier.Starter;
        host.SubscriptionStatus = SubscriptionStatus.Active;
        await world.Db.SaveChangesAsync();
        Assert.Single((await service.ListAsync(portal, default)).Offers);
        var order = await service.OrderAsync(portal, extra!.Value, 1, requestId, default);
        host.SubscriptionStatus = SubscriptionStatus.Canceled;
        await world.Db.SaveChangesAsync();
        Assert.Equal(45m, order.Amount);
        Assert.Equal(GuestHostExtraStatus.AwaitingAuthorization, order.Status);
        Assert.Equal(order, await service.OrderAsync(portal, extra.Value, 1, requestId, default));
        await Assert.ThrowsAsync<DomainConflictException>(() => service.ChangeStatusAsync(portal.OrgId, portal.BookingId,
            order.Id, GuestHostExtraStatus.CapturePending, true, default));
        Assert.Empty((await service.ListAsync(portal, default)).Offers);

        var intent = new PaymentIntent
        {
            Id = "pi_extra",
            ClientSecret = "pi_extra_secret_mock",
            Status = "requires_payment_method",
            Currency = "eur",
            Amount = 4500,
            CaptureMethod = "manual",
            Metadata = new() { ["order_id"] = order.Id.ToString("D"), ["org_id"] = portal.OrgId.ToString("D") },
        };
        stripe.Setup(x => x.CreateConnectedAuthorizationAsync(
                "acct_extra", 4500, "eur", It.Is<Dictionary<string, string>>(m => m["kind"] == "guest-host-extra"),
                $"guest-host-extra:{order.Id:N}", "Culla e kit bimbo", default))
            .ReturnsAsync(intent);
        Assert.Equal("acct_extra", (await service.PayAsync(portal, order.Id, default)).StripeAccountId);
        intent.Status = "requires_capture";
        intent.AmountCapturable = 4500;
        await service.ObserveAsync(intent, "acct_other", default);
        Assert.Equal(GuestHostExtraStatus.AwaitingAuthorization, Assert.Single((await service.ListAsync(portal, default)).Orders).Status);
        Assert.False(Assert.Single((await service.ListAsync(portal, default)).Orders).CardHeld);
        await service.ObserveAsync(intent, "acct_extra", default);
        var held = Assert.Single((await service.ListAsync(portal, default)).Orders);
        Assert.Equal(GuestHostExtraStatus.Requested, held.Status);
        Assert.True(held.CardHeld);

        stripe.Setup(x => x.GetPaymentIntentAsync(intent.Id, "acct_extra", default)).ReturnsAsync(intent);
        stripe.Setup(x => x.CaptureConnectedAuthorizationAsync("acct_extra", intent.Id,
                $"guest-host-extra-capture:{order.Id:N}", default))
            .ReturnsAsync(new PaymentIntent { Id = intent.Id, Currency = "eur", Status = "processing" });
        if (earlyCheckIn)
        {
            var conflict = await Assert.ThrowsAsync<DomainConflictException>(() => service.ChangeStatusAsync(portal.OrgId, portal.BookingId,
                order.Id, GuestHostExtraStatus.CapturePending, true, default));
            Assert.Equal("guest_host_extra_time_required", conflict.Code);
            Assert.Equal(GuestHostExtraStatus.Requested, Assert.Single((await service.ListAsync(portal, default)).Orders).Status);
            stripe.Verify(x => x.CaptureConnectedAuthorizationAsync("acct_extra", intent.Id,
                $"guest-host-extra-capture:{order.Id:N}", default), Times.Never);
        }
        Assert.True(await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, order.Id,
            GuestHostExtraStatus.CapturePending, true, default, earlyCheckIn ? "12:30" : null));
        Assert.Equal(earlyCheckIn ? "12:30" : null, Assert.Single((await service.ListAsync(portal, default)).Orders).AgreedTime);
        Assert.Equal(GuestHostExtraStatus.CapturePending, Assert.Single((await service.ListAsync(portal, default)).Orders).Status);

        intent.Status = "succeeded";
        intent.AmountCapturable = 0;
        intent.AmountReceived = 4500;
        await service.ObserveAsync(intent, "acct_extra", default);
        Assert.True(await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, order.Id,
            GuestHostExtraStatus.Fulfilled, true, default));
        await service.ObserveAsync(intent, "acct_extra", default);
        Assert.Equal(GuestHostExtraStatus.Fulfilled, Assert.Single((await service.ListAsync(portal, default)).Orders).Status);
    }

    [Fact]
    public async Task PaidServicesPolicyAppliesToCatalogAndDirectOrderRequests()
    {
        using var world = new GuestPortalTestWorld();
        var portal = await OpenAsync(world);
        var policy = new Mock<IGuestPortalPolicy>();
        policy.Setup(x => x.CanShowPaidServicesAsync(portal, default)).ReturnsAsync(false);
        var service = Service(world, new Mock<IStripeService>(MockBehavior.Strict), policy.Object);
        var (extra, _) = await service.SaveAsync(portal.OrgId, portal.PropertyId, Guid.Empty,
            new GuestHostExtra { Name = "Kit", Price = 15m }, true, _ => Task.FromResult(true), default);
        Assert.Empty((await service.ListAsync(portal, default)).Offers);
        await Assert.ThrowsAsync<DomainConflictException>(() => service.OrderAsync(portal, extra!.Value, 1, Guid.NewGuid(), default));
    }

    [Theory]
    [InlineData(GuestHostExtraCalendar.EarlyCheckIn, "12:30", "17:00")]
    [InlineData(GuestHostExtraCalendar.LateCheckOut, "15:30", "09:00")]
    public async Task PaidCalendarExtra_OnlyTheHostCanAgreeAValidLocalTime(
        GuestHostExtraCalendar calendar, string valid, string wrongSide)
    {
        using var world = new GuestPortalTestWorld();
        var portal = await OpenAsync(world);
        var flags = new TestFeatureFlags(FeatureFlags.GuestPortal, FeatureFlags.BookingFlowAgreedTimes);
        var stripe = new Mock<IStripeService>(MockBehavior.Strict);
        var service = new GuestHostExtraService(world.Db, stripe.Object, CommercialTestWorkspace.Configuration,
            [], world.Clock, world.Logs.CreateLogger<GuestHostExtraService>(), flags);
        var (extra, _) = await service.SaveAsync(portal.OrgId, portal.PropertyId, Guid.Empty, new GuestHostExtra
        {
            Name = "Orario personalizzato",
            Price = 15m,
            Calendar = calendar,
        }, true, _ => Task.FromResult(true), default);
        var view = await service.OrderAsync(portal, extra!.Value, 1, Guid.NewGuid(), default);
        Assert.Equal(calendar, view.AgreedCalendar);
        Assert.Null(view.AgreedTime);
        var order = await world.Db.GuestHostExtraOrders.SingleAsync();
        order.Status = GuestHostExtraStatus.Paid;
        await world.Db.SaveChangesAsync();
        Task<bool> Agree(string time, bool host = true) => service.ChangeStatusAsync(
            portal.OrgId, portal.BookingId, order.Id, GuestHostExtraStatus.Paid, host, default, time);
        Assert.False(await service.ChangeStatusAsync(Guid.NewGuid(), portal.BookingId, order.Id,
            GuestHostExtraStatus.Paid, true, default, valid));
        await Assert.ThrowsAsync<DomainConflictException>(() => Agree(valid, false));
        await Assert.ThrowsAsync<DomainConflictException>(() => Agree("25:99"));
        await Assert.ThrowsAsync<DomainConflictException>(() => Agree(wrongSide));
        Assert.True(await Agree(valid));
        Assert.True(await Agree(valid));
        world.Db.ChangeTracker.Clear();
        var departures = await world.Db.OutboxEvents.CountAsync(e => e.OrgId == portal.OrgId
            && e.EntityId == portal.BookingId && e.EventType == DomainEventType.LateCheckoutConfirmed);
        Assert.Equal(calendar == GuestHostExtraCalendar.LateCheckOut ? 1 : 0, departures);
        Assert.Equal(valid, Assert.Single((await service.ListAsync(portal, default)).Orders).AgreedTime);
        var stay = (await world.OverviewService(flags: flags).GetAsync(portal))!.Stay;
        Assert.Equal(calendar == GuestHostExtraCalendar.EarlyCheckIn ? valid : null, stay.AgreedCheckInTime);
        Assert.Equal(calendar == GuestHostExtraCalendar.LateCheckOut ? valid : null, stay.AgreedCheckOutTime);
        var ordinary = (await world.OverviewService().GetAsync(portal))!.Stay;
        Assert.Equal(stay.AgreedCheckInTime, ordinary.AgreedCheckInTime);
        Assert.Equal(stay.AgreedCheckOutTime, ordinary.AgreedCheckOutTime);
        var disabled = Service(world, stripe);
        Assert.Equal(valid, disabled.View(order).AgreedTime);
        Assert.Equal(calendar, disabled.View(order).AgreedCalendar);
        await Assert.ThrowsAsync<DomainConflictException>(() => disabled.ChangeStatusAsync(
            portal.OrgId, portal.BookingId, order.Id, GuestHostExtraStatus.Paid, true, default, wrongSide));
    }

    private static async Task<PortalContext> OpenAsync(GuestPortalTestWorld world)
    {
        world.Org.ConnectChargesEnabled = true;
        world.Org.StripeConnectedAccountId = "acct_extra";
        world.Db.Orgs.Update(world.Org);
        await world.Db.SaveChangesAsync();
        world.Db.ChangeTracker.Clear();
        return await world.ContextAsync();
    }

    private static GuestHostExtraService Service(GuestPortalTestWorld world, Mock<IStripeService> stripe,
        params IGuestPortalPolicy[] policies) =>
        new(world.Db, stripe.Object,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Stripe:PublishableKey"] = "pk_test_mock" }).Build(),
            policies, world.Clock, world.Logs.CreateLogger<GuestHostExtraService>());
}
