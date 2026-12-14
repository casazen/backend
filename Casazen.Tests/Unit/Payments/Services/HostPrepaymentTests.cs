using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class HostPrepaymentTests
{
    [Fact]
    public async Task TakeCreatesOneStripeIntent_WorkWaitsForVerifiedFunds_ReleaseWaitsForCompletion()
    {
        using var s = await ServiceRequestScenario.CreateAsync(snapshotMarketplaceTerms: true);
        await s.EnablePaymentsAsync();
        var request = await s.RequestAsync(durationMinutes: ServiceRequestScenario.ServiceMinutes);
        Assert.Equal(10m, request.HostSurchargePercent);
        Assert.Equal(ServiceRequestPaymentMode.Online, request.PaymentMode);
        request = await s.Service.TakeAsync(request.Id, s.SupplierOrgId, ServiceRequestScenario.SupplierUserId,
            new TakeServiceRequestCommand(QuotedAmountCents: 20_000));
        var payment = Assert.Single(await s.PaymentsOfAsync(request.Id));
        Assert.Equal(ServiceFundsModel.PlatformHeld, payment.FundsModel);
        Assert.Equal(ServicePaymentStatus.Requested, payment.Status);
        Assert.Equal(22_000, payment.AmountCents);
        Assert.True(payment.CommissionAddedToPrice);
        Assert.True(payment.PrepaidAtAcceptance);
        var lines = ServiceRequestJson.ReadPriceLines(payment.LineItemsJson);
        Assert.Equal(22_000, lines.Sum(line => line.AmountCents));
        Assert.Equal(2_000, Assert.Single(lines, line => line.Kind == ServiceRequestPriceLineKinds.PlatformFee).AmountCents);
        Assert.Equal(2_000, payment.ApplicationFeeCents);
        Assert.Equal(20_000, payment.NetCents);
        Assert.NotNull(payment.StripePaymentIntentId);
        await s.Payments.CreateHostSessionAsync(request.Id, s.HostOrgId);
        Assert.Equal(22_000, Assert.Single(s.Kit.PlatformGateway.Created).AmountCents);
        s.Clock.Advance(request.ScheduledEndUtc!.Value - s.Clock.GetUtcNow().UtcDateTime);
        var proof = new CompleteServiceRequestCommand(Notes: "Intervento eseguito come da accordi");
        await Assert.ThrowsAsync<DomainConflictException>(() => s.Service.StartAsync(request.Id, s.SupplierOrgId));
        await Assert.ThrowsAsync<DomainConflictException>(() => s.Service.CompleteAsync(request.Id, s.SupplierOrgId, proof));

        var charge = s.Kit.PlatformGateway.SetStatus(payment.StripePaymentIntentId!, "succeeded");
        await s.Payments.ApplyPaymentIntentEventAsync(new ServicePaymentIntentEvent(
            "evt_prepay", "payment_intent.succeeded", charge.Id, null, payment.Id,
            charge.AmountCents, charge.AmountReceivedCents, charge.Currency, charge.ApplicationFeeCents, null,
            s.Clock.GetUtcNow().UtcDateTime, 0, charge.LatestChargeId));
        var held = Assert.Single(await s.PaymentsOfAsync(request.Id));
        Assert.Equal(ServicePaymentStatus.Held, held.Status);
        Assert.Null(held.ReleaseAt);
        await s.Service.StartAsync(request.Id, s.SupplierOrgId);
        await s.Service.CompleteAsync(request.Id, s.SupplierOrgId, proof);
        var offline = await Assert.ThrowsAsync<DomainRuleException>(() => s.Service.RecordOfflinePaymentAsync(
            request.Id, s.SupplierOrgId, ServiceRequestScenario.SupplierUserId, "Pagamento esterno"));
        Assert.Equal(ServicePaymentErrors.OnlinePayment, offline.Code);
        await Assert.ThrowsAsync<DomainRuleException>(() => s.Service.ConfirmOkAsHostAsync(request.Id, s.HostOrgId));
        var completed = Assert.Single(await s.PaymentsOfAsync(request.Id));
        Assert.Equal(payment.Id, completed.Id);
        Assert.True(completed.ReleaseAt > s.Clock.GetUtcNow().UtcDateTime);
        Assert.Empty(s.Kit.PlatformGateway.Transfers);
        s.Clock.SetUtcNow(completed.ReleaseAt!.Value);
        Assert.Equal(1, (await s.Payments.RunFundsAsync()).Released);
        Assert.Equal(20_000, Assert.Single(s.Kit.PlatformGateway.TransferRequests).AmountCents);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationWithdrawsTheIntentOrRefundsTheFullPayment(bool paid)
    {
        using var s = await ServiceRequestScenario.CreateAsync(snapshotMarketplaceTerms: true);
        await s.EnablePaymentsAsync();
        var request = await s.TakenAsync();
        var initial = Assert.Single(await s.PaymentsOfAsync(request.Id));
        if (paid)
        {
            var charge = s.Kit.PlatformGateway.SetStatus(initial.StripePaymentIntentId!, "succeeded");
            await s.Payments.ApplyPaymentIntentEventAsync(new ServicePaymentIntentEvent(
                "evt_prepay", "payment_intent.succeeded", charge.Id, null, initial.Id,
                charge.AmountCents, charge.AmountReceivedCents, charge.Currency, charge.ApplicationFeeCents, null,
                s.Clock.GetUtcNow().UtcDateTime, 0, charge.LatestChargeId));
        }

        await s.Service.CancelAsHostAsync(request.Id, s.HostOrgId, "Soggiorno annullato");
        var payment = Assert.Single(await s.PaymentsOfAsync(request.Id));
        Assert.Equal(paid ? ServicePaymentStatus.Refunded : ServicePaymentStatus.Canceled, payment.Status);
        Assert.Equal(6_600, payment.AmountCents);
        Assert.Equal(paid ? 6_600 : 0, payment.RefundedCents);
        if (paid)
            Assert.Equal(6_600, Assert.Single(s.Kit.PlatformGateway.RefundRequests).AmountCents);
        Assert.Empty(s.Kit.PlatformGateway.Transfers);
    }

    [Fact]
    public async Task UnavailableStripeCannotBecomeAManualBooking()
    {
        using var s = await ServiceRequestScenario.CreateAsync(snapshotMarketplaceTerms: true);
        await s.EnablePaymentsAsync(ready: false);
        var request = await s.RequestAsync();
        Assert.Equal(10m, request.HostSurchargePercent);
        Assert.Equal(ServiceRequestPaymentMode.Online, request.PaymentMode);
        var ex = await Assert.ThrowsAsync<DomainConflictException>(() =>
            s.Service.TakeAsync(request.Id, s.SupplierOrgId, ServiceRequestScenario.SupplierUserId));
        Assert.Equal(ServicePaymentErrors.SupplierNotReady, ex.Code);
        Assert.Equal(ServiceRequestStatus.Richiesto, (await s.ReadAsync(request.Id)).Status);
        Assert.Empty(await s.PaymentsOfAsync(request.Id));
    }
}
