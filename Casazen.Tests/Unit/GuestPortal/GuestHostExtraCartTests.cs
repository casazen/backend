using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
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

public sealed class GuestHostExtraCartTests : IDisposable
{
    private readonly GuestPortalTestWorld _world = new();
    private readonly Mock<IStripeService> _stripe = new(MockBehavior.Strict);

    public void Dispose() => _world.Dispose();

    [Fact]
    public async Task PayCartAsync_InstantAndApprovedExtras_ChargesTheTotalOnceAndPaysBoth()
    {
        var (portal, service, breakfast, late) = await SetupAsync();
        var first = await service.OrderAsync(portal, breakfast, 2, Guid.NewGuid(), default);
        var second = await ApprovedAsync(portal, service, late);
        Dictionary<string, string>? metadata = null;
        var intent = Intent("pi_cart", "requires_payment_method", 5400);
        _stripe.Setup(x => x.CreateConnectedAccountPaymentIntentAsync("acct_extra", 5400, "eur",
                It.IsAny<Dictionary<string, string>>(), It.Is<string>(k => k.StartsWith("guest-host-extra-cart:")),
                "Colazione, Late check-out", default))
            .Callback((string _, long _, string _, Dictionary<string, string> data, string _, string? _, CancellationToken _) => metadata = data)
            .ReturnsAsync(intent);

        var payment = await service.PayCartAsync(portal, [first.Id, second.Id], default);

        Assert.Equal(("pi_cart_secret", "acct_extra"), (payment.ClientSecret, payment.StripeAccountId));
        Assert.Equal($"{first.Id:D},{second.Id:D}", metadata!["order_ids"]);
        intent.Status = "succeeded";
        intent.AmountReceived = 5400;
        intent.Metadata = metadata;
        await service.ObserveAsync(intent, "acct_extra", default);
        Assert.All(await _world.Db.GuestHostExtraOrders.AsNoTracking().ToListAsync(),
            order => Assert.Equal(GuestHostExtraStatus.Paid, order.Status));
    }

    [Fact]
    public async Task ObserveAsync_ReceivedLessThanTheCart_PaysNothing()
    {
        var (portal, service, breakfast, late) = await SetupAsync();
        var first = await service.OrderAsync(portal, breakfast, 1, Guid.NewGuid(), default);
        var second = await ApprovedAsync(portal, service, late);
        var intent = Intent("pi_cart", "requires_payment_method", 4200);
        Dictionary<string, string>? metadata = null;
        _stripe.Setup(x => x.CreateConnectedAccountPaymentIntentAsync("acct_extra", 4200, "eur",
                It.IsAny<Dictionary<string, string>>(), It.IsAny<string>(), It.IsAny<string?>(), default))
            .Callback((string _, long _, string _, Dictionary<string, string> data, string _, string? _, CancellationToken _) => metadata = data)
            .ReturnsAsync(intent);
        await service.PayCartAsync(portal, [first.Id, second.Id], default);

        intent.Status = "succeeded";
        intent.AmountReceived = 1200;
        intent.Metadata = metadata;
        await service.ObserveAsync(intent, "acct_extra", default);

        Assert.All(await _world.Db.GuestHostExtraOrders.AsNoTracking().ToListAsync(),
            order => Assert.Equal(GuestHostExtraStatus.ReadyToPay, order.Status));
    }

    [Fact]
    public async Task PayCartAsync_SameCartAgain_ReusesTheOpenPayment()
    {
        var (portal, service, breakfast, late) = await SetupAsync();
        var first = await service.OrderAsync(portal, breakfast, 1, Guid.NewGuid(), default);
        var second = await ApprovedAsync(portal, service, late);
        var intent = Intent("pi_cart", "requires_payment_method", 4200);
        _stripe.Setup(x => x.CreateConnectedAccountPaymentIntentAsync("acct_extra", 4200, "eur",
                It.IsAny<Dictionary<string, string>>(), It.IsAny<string>(), It.IsAny<string?>(), default)).ReturnsAsync(intent);
        _stripe.Setup(x => x.GetPaymentIntentAsync("pi_cart", "acct_extra", default)).ReturnsAsync(intent);

        await service.PayCartAsync(portal, [first.Id, second.Id], default);
        var again = await service.PayCartAsync(portal, [second.Id, first.Id], default);

        Assert.Equal("pi_cart_secret", again.ClientSecret);
        _stripe.Verify(x => x.CreateConnectedAccountPaymentIntentAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(),
            It.IsAny<Dictionary<string, string>>(), It.IsAny<string>(), It.IsAny<string?>(), default), Times.Once);
    }

    [Fact]
    public async Task PayAsync_ExtraInACartPayment_ResumesTheCartInsteadOfChargingItAlone()
    {
        var (portal, service, breakfast, late) = await SetupAsync();
        var first = await service.OrderAsync(portal, breakfast, 1, Guid.NewGuid(), default);
        var second = await ApprovedAsync(portal, service, late);
        var intent = Intent("pi_cart", "requires_payment_method", 4200);
        _stripe.Setup(x => x.CreateConnectedAccountPaymentIntentAsync("acct_extra", 4200, "eur",
                It.IsAny<Dictionary<string, string>>(), It.IsAny<string>(), It.IsAny<string?>(), default)).ReturnsAsync(intent);
        _stripe.Setup(x => x.GetPaymentIntentAsync("pi_cart", "acct_extra", default)).ReturnsAsync(intent);
        await service.PayCartAsync(portal, [first.Id, second.Id], default);

        Assert.Equal("pi_cart_secret", (await service.PayAsync(portal, second.Id, default)).ClientSecret);
        _stripe.Verify(x => x.CreateConnectedAccountPaymentIntentAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(),
            It.IsAny<Dictionary<string, string>>(), It.IsAny<string>(), It.IsAny<string?>(), default), Times.Once);
    }

    [Fact]
    public async Task ChangeStatusAsync_GuestRemovesOneExtra_LeavesTheOthersInTheCart()
    {
        var (portal, service, breakfast, late) = await SetupAsync();
        var first = await service.OrderAsync(portal, breakfast, 1, Guid.NewGuid(), default);
        var second = await ApprovedAsync(portal, service, late);
        var intent = Intent("pi_cart", "requires_payment_method", 4200);
        _stripe.Setup(x => x.CreateConnectedAccountPaymentIntentAsync("acct_extra", 4200, "eur",
                It.IsAny<Dictionary<string, string>>(), It.IsAny<string>(), It.IsAny<string?>(), default)).ReturnsAsync(intent);
        _stripe.Setup(x => x.GetPaymentIntentAsync("pi_cart", "acct_extra", default)).ReturnsAsync(intent);
        _stripe.Setup(x => x.CancelPaymentIntentAsync("pi_cart", "acct_extra", $"guest-host-extra-cancel:{first.Id:N}", default))
            .ReturnsAsync(Intent("pi_cart", "canceled", 4200));
        await service.PayCartAsync(portal, [first.Id, second.Id], default);

        Assert.True(await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, first.Id, GuestHostExtraStatus.Cancelled, false, default));
        var cancelled = Intent("pi_cart", "canceled", 4200);
        cancelled.Metadata = new() { ["kind"] = "guest-host-extra", ["order_ids"] = $"{first.Id:D},{second.Id:D}", ["org_id"] = portal.OrgId.ToString("D") };
        await service.ObserveAsync(cancelled, "acct_extra", default);

        var kept = await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync(x => x.Id == second.Id);
        Assert.Equal(GuestHostExtraStatus.ReadyToPay, kept.Status);
        Assert.Null(kept.StripeIntentId);
        Assert.Equal(GuestHostExtraStatus.Cancelled, (await _world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync(x => x.Id == first.Id)).Status);
    }

    [Fact]
    public async Task ChangeQuantityAsync_PaymentStarted_ReleasesItAndRepricesTheExtra()
    {
        var (portal, service, breakfast, late) = await SetupAsync();
        var first = await service.OrderAsync(portal, breakfast, 1, Guid.NewGuid(), default);
        var second = await ApprovedAsync(portal, service, late);
        var intent = Intent("pi_cart", "requires_payment_method", 4200);
        _stripe.Setup(x => x.CreateConnectedAccountPaymentIntentAsync("acct_extra", 4200, "eur",
                It.IsAny<Dictionary<string, string>>(), It.IsAny<string>(), It.IsAny<string?>(), default)).ReturnsAsync(intent);
        _stripe.Setup(x => x.GetPaymentIntentAsync("pi_cart", "acct_extra", default)).ReturnsAsync(intent);
        _stripe.Setup(x => x.CancelPaymentIntentAsync("pi_cart", "acct_extra", "guest-host-extra-release:pi_cart", default))
            .ReturnsAsync(Intent("pi_cart", "canceled", 4200));
        await service.PayCartAsync(portal, [first.Id, second.Id], default);

        var changed = await service.ChangeQuantityAsync(portal, first.Id, 3, default);

        Assert.Equal((3, 36m), (changed.Quantity, changed.Amount));
        Assert.All(await _world.Db.GuestHostExtraOrders.AsNoTracking().ToListAsync(), order => Assert.Null(order.StripeIntentId));
        _stripe.Verify(x => x.CancelPaymentIntentAsync("pi_cart", "acct_extra", "guest-host-extra-release:pi_cart", default), Times.Once);
    }

    [Fact]
    public async Task ChangeQuantityAsync_ApprovedExtra_KeepsWhatTheHostApproved()
    {
        var (portal, service, _, late) = await SetupAsync();
        var approved = await ApprovedAsync(portal, service, late);

        await Assert.ThrowsAsync<DomainConflictException>(() => service.ChangeQuantityAsync(portal, approved.Id, 2, default));
    }

    [Fact]
    public async Task PayCartAsync_PaymentDeadlinePassed_IsRefused()
    {
        var (portal, service, _, late) = await SetupAsync();
        var approved = await ApprovedAsync(portal, service, late);
        var order = await _world.Db.GuestHostExtraOrders.SingleAsync(x => x.Id == approved.Id);
        order.PaymentDueAt = GuestPortalTestWorld.Now.UtcDateTime.AddMinutes(-1);
        await _world.Db.SaveChangesAsync();

        await Assert.ThrowsAsync<DomainConflictException>(() => service.PayCartAsync(portal, [approved.Id], default));
        _stripe.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ListAsync_CartOn_KeepsAnExtraInTheCartInTheCatalog()
    {
        var (portal, service, breakfast, _) = await SetupAsync();
        var order = await service.OrderAsync(portal, breakfast, 2, Guid.NewGuid(), default);

        var (offers, orders) = await service.ListAsync(portal, default);

        Assert.Contains(offers, x => x.Id == breakfast);
        var listed = Assert.Single(orders);
        Assert.Equal((order.Id, breakfast, true), (listed.Id, listed.ExtraId, listed.InCart));
    }

    [Fact]
    public async Task ListAsync_CartOff_HidesAnOrderedExtraAsBefore()
    {
        var (portal, service, breakfast, _) = await SetupAsync(new TestFeatureFlags(FeatureFlags.GuestExtrasPayAfterApproval));
        await service.OrderAsync(portal, breakfast, 2, Guid.NewGuid(), default);

        var (offers, orders) = await service.ListAsync(portal, default);

        Assert.DoesNotContain(offers, x => x.Id == breakfast);
        Assert.False(Assert.Single(orders).InCart);
    }

    private async Task<(PortalContext Portal, GuestHostExtraService Service, Guid Breakfast, Guid Late)> SetupAsync(IFeatureFlags? flags = null)
    {
        _world.Org.ConnectChargesEnabled = true;
        _world.Org.StripeConnectedAccountId = "acct_extra";
        _world.Db.Orgs.Update(_world.Org);
        await _world.Db.SaveChangesAsync();
        _world.Db.ChangeTracker.Clear();
        var portal = await _world.ContextAsync();
        var service = new GuestHostExtraService(_world.Db, _stripe.Object,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Stripe:PublishableKey"] = "pk_test_mock" }).Build(),
            [], _world.Clock, _world.Logs.CreateLogger<GuestHostExtraService>(),
            flags ?? new TestFeatureFlags(FeatureFlags.GuestExtrasPayAfterApproval, FeatureFlags.GuestExtrasCart),
            new GuestHostExtraEmails(_world.Db, _world.LinkService(), new RecordingEmailQueue(), _world.Logs.CreateLogger<GuestHostExtraEmails>()));
        var (breakfast, _) = await service.SaveAsync(portal.OrgId, portal.PropertyId, Guid.Empty, new GuestHostExtra
        {
            Name = "Colazione",
            Price = 12m,
            Pricing = GuestHostExtraPricing.PerUnit,
        }, true, _ => Task.FromResult(true), default);
        var (late, _) = await service.SaveAsync(portal.OrgId, portal.PropertyId, Guid.Empty, new GuestHostExtra
        {
            Name = "Late check-out",
            Price = 30m,
            Pricing = GuestHostExtraPricing.Fixed,
            RequiresApproval = true,
        }, true, _ => Task.FromResult(true), default);
        return (portal, service, breakfast!.Value, late!.Value);
    }

    private static async Task<GuestHostExtraOrderView> ApprovedAsync(PortalContext portal, GuestHostExtraService service, Guid extra)
    {
        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);
        await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, order.Id, GuestHostExtraStatus.CapturePending, true, default);
        return order;
    }

    private static PaymentIntent Intent(string id, string status, long amount) => new()
    {
        Id = id,
        ClientSecret = $"{id}_secret",
        Status = status,
        Currency = "eur",
        Amount = amount,
        Metadata = [],
    };
}
