using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.GuestPortal;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// CasaZen's guarantee on the services of the marketplace suppliers (decision of the product owner, 2026-12-04): the client pays the supplier's price plus 10%,
/// CasaZen keeps the money a day after the service and keeps the 10% even when a dispute gives back part or all of the price; a supplier the host invited costs
/// nothing on top. Over the real <see cref="Casazen.Infrastructure.Services.SupplierPaymentService"/>, the in-memory database and the fake platform gateway.
/// </summary>
public class SupplierServiceGuaranteeTests
{
    private const int Price = ServiceRequestScenario.ServicePriceCents;
    private const int Guarantee = Price / 10;
    private const string IntentId = "pi_guarantee_test";

    [Fact]
    public async Task HostRequest_ToAMarketplaceSupplier_WithTheGuarantee_PaysTenPercentOnTop()
    {
        using var s = await HeldForHostsAsync();
        var completed = await s.CompletedOnlineAsync();

        var payment = await s.OnlyPaymentOfAsync(completed.Id);
        Assert.True(payment.Guaranteed);
        Assert.True(payment.CommissionAddedToPrice);
        Assert.Equal(Price + Guarantee, payment.AmountCents);
        Assert.Equal(Guarantee, payment.ApplicationFeeCents);
        Assert.Equal(Price, payment.NetCents);
        var lines = ServiceRequestJson.ReadPriceLines(payment.LineItemsJson);
        Assert.Contains(lines, line => line is { Kind: ServiceRequestPriceLineKinds.PlatformFee, Label: "Garanzia CasaZen", AmountCents: Guarantee });
        Assert.Equal(payment.AmountCents, lines.Sum(line => line.AmountCents));
    }

    [Fact]
    public async Task HostRequest_ToASupplierTheHostInvited_CostsNothingOnTop_AndHasNoGuarantee()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        s.Db.TrustedSuppliers.Add(new TrustedSupplier
        {
            OrgId = s.HostOrgId,
            SupplierOrgId = s.SupplierOrgId,
            HostOrigin = true,
            CreatedAt = s.Clock.GetUtcNow().UtcDateTime,
        });
        await s.Db.SaveChangesAsync();

        var completed = await s.CompletedOnlineAsync();

        var payment = await s.OnlyPaymentOfAsync(completed.Id);
        Assert.False(payment.Guaranteed);
        Assert.Equal(Price, payment.AmountCents);
        Assert.Equal(0, payment.ApplicationFeeCents);
    }

    [Fact]
    public async Task GuaranteeCentsFor_IsTheCommissionPercentOnTopOfThePrice()
    {
        using var s = await ServiceRequestScenario.CreateAsync();

        Assert.Equal(Guarantee, s.Payments.GuaranteeCentsFor(Price));
        Assert.Equal(0, s.Payments.GuaranteeCentsFor(0));
    }

    [Fact]
    public async Task ARequestSavedWithoutItsSurcharge_StillPaysTheGuaranteeOnTop_NeverOutOfTheSuppliersPrice()
    {
        using var s = await HeldForHostsAsync();
        await s.EnablePaymentsAsync();
        var request = await s.TakenAsync();
        var stored = await s.Db.ServiceRequests.SingleAsync(r => r.Id == request.Id);
        stored.HostSurchargePercent = null;
        await s.Db.SaveChangesAsync();
        s.Db.ChangeTracker.Clear();

        await s.CompleteAfterWorkAsync(request.Id, s.SupplierOrgId, new CompleteServiceRequestCommand(FinalAmountCents: Price));

        var payment = await s.OnlyPaymentOfAsync(request.Id);
        Assert.True(payment.Guaranteed);
        Assert.Equal(Price + Guarantee, payment.AmountCents);
        Assert.Equal(Price, payment.NetCents);
    }

    [Fact]
    public async Task TheMoneyOfAGuaranteedPayment_WaitsADayAfterTheService()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var (_, paymentId) = await HeldAsync(s, guaranteed: true);

        var payment = await s.Db.ServiceRequestPayments.AsNoTracking().SingleAsync(p => p.Id == paymentId);

        Assert.True(payment.Guaranteed);
        Assert.Equal(ServicePaymentStatus.Held, payment.Status);
        Assert.Equal(s.Clock.GetUtcNow().UtcDateTime.AddHours(24), payment.ReleaseAt);
    }

    [Fact]
    public async Task HostRequest_ToASupplierTheHostInvited_HeldByCasaZen_HasNoGuarantee_AndNoLine()
    {
        using var s = await HeldForHostsAsync();
        s.Db.TrustedSuppliers.Add(new TrustedSupplier
        {
            OrgId = s.HostOrgId,
            SupplierOrgId = s.SupplierOrgId,
            HostOrigin = true,
            CreatedAt = s.Clock.GetUtcNow().UtcDateTime,
        });
        await s.Db.SaveChangesAsync();

        var completed = await s.CompletedOnlineAsync();

        var payment = await s.OnlyPaymentOfAsync(completed.Id);
        Assert.Equal(ServiceFundsModel.PlatformHeld, payment.FundsModel);
        Assert.False(payment.Guaranteed);
        Assert.Equal(Price, payment.AmountCents);
        Assert.DoesNotContain(ServiceRequestJson.ReadPriceLines(payment.LineItemsJson), line => line.Kind == ServiceRequestPriceLineKinds.PlatformFee);
    }

    [Fact]
    public async Task ARefundOfAGuaranteedPayment_ComesOutOfTheSuppliersPrice_AndCasazenKeepsTheGuarantee()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var (_, paymentId) = await HeldAsync(s, guaranteed: true, due: true);

        var refund = await s.Payments.RefundAsync(paymentId, 1_100, "dispute", "admin-1", keepCommission: true);
        await s.Payments.RunFundsAsync();

        Assert.Equal(1_100, refund.AmountCents);
        Assert.Equal(Price - 1_100, Assert.Single(s.Kit.PlatformGateway.TransferRequests).AmountCents);
        var stored = await s.Db.ServiceRequestPaymentRefunds.AsNoTracking().SingleAsync(r => r.ServiceRequestPaymentId == paymentId);
        Assert.Equal(0, stored.ApplicationFeeRefundedCents ?? 0);
    }

    [Fact]
    public async Task ADisputeRefund_OfAGuaranteedPayment_NeverGivesBackTheGuarantee()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var (_, paymentId) = await HeldAsync(s, guaranteed: true, due: true);

        var refusal = await Assert.ThrowsAsync<DomainRuleException>(
            async () => await s.Payments.RefundAsync(paymentId, Price + 1, "dispute", "admin-1", keepCommission: true));

        Assert.Equal(ServicePaymentErrors.RefundAmountExceeds, refusal.Code);
        Assert.Empty(s.Kit.PlatformGateway.RefundRequests);
    }

    [Fact]
    public async Task TheHost_SeesTheGuarantee_TheDeadline_AndWhatItCanDo_OnlyForItsOwnPayment()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var (requestId, _) = await HeldAsync(s, guaranteed: true);

        var view = await s.Payments.FindPaymentForHostAsync(requestId, s.HostOrgId);

        Assert.NotNull(view);
        Assert.True(view.Guaranteed);
        Assert.True(view.HeldByCasaZen);
        Assert.Equal(Price + Guarantee, view.AmountCents);
        Assert.Equal(Guarantee, view.GuaranteeCents);
        Assert.Equal(s.Clock.GetUtcNow().UtcDateTime.AddHours(24), view.ReleaseAt);
        Assert.True(view.CanConfirmOk);
        Assert.True(view.CanReportProblem);
        Assert.Null(await s.Payments.FindPaymentForHostAsync(requestId, Guid.NewGuid()));
    }

    [Theory]
    [InlineData(0, 1000, 100)]
    [InlineData(300, 700, 100)]
    [InlineData(1000, 0, 100)]
    [InlineData(1050, 0, 50)]
    public void ServiceGuarantee_TheSupplierBearsTheRefund_UpToItsPrice_ThenTheGuaranteeGoesBack(int refunded, int supplierLeft, int guaranteeKept)
    {
        Assert.Equal(supplierLeft, 1000 - ServiceGuarantee.SupplierRefundShare(1000, refunded));
        Assert.Equal(guaranteeKept, 100 - ServiceGuarantee.FeeRefundedCents(100, 1000, refunded));
    }

    [Fact]
    public void ServiceGuarantee_ADisputeGivesBackAtMostTheSuppliersPrice_WhenThePaymentIsGuaranteed()
    {
        Assert.Equal(1000, ServiceGuarantee.DisputeRefundBase(1100, 1000, commissionAddedToPrice: true, guaranteed: true));
        Assert.Equal(1100, ServiceGuarantee.DisputeRefundBase(1100, 1000, commissionAddedToPrice: true, guaranteed: false));
        Assert.Equal(900, ServiceGuarantee.DisputeRefundBase(1000, 900, commissionAddedToPrice: false, guaranteed: false));
        Assert.Equal(1000, ServiceGuarantee.SupplierPriceCents(1100, 100, commissionAddedToPrice: true));
        Assert.Equal(1000, ServiceGuarantee.SupplierPriceCents(1000, 100, commissionAddedToPrice: false));
    }

    [Theory]
    [InlineData(true, 3_000, 1000, 6_973, 727)]
    [InlineData(false, 3_000, 1000, 6_973, 727)]
    [InlineData(true, 10_000, 1000, 609, 91)]
    public void GuestPortal_MarketplaceOrder_RefundsCommissionProportionally(
        bool guaranteed, int refund, int commission, int supplier, int platform)
    {
        var order = new GuestSupplierOrder
        {
            ServiceName = "TEST Pulizia",
            SupplierName = "TEST Fornitore",
            HostOrigin = false,
            Guaranteed = guaranteed,
            SupplierPriceCents = 10_000,
            CommissionCents = commission,
            RefundCents = refund,
        };

        Assert.Equal(new GuestSupplierPayouts.Shares(supplier, 0, platform), GuestSupplierPayouts.Split(order, 300));
        Assert.Equal(11_000, GuestSupplierOrders.RefundCap(order));
        Assert.Equal(commission, GuestSupplierOrders.CommissionRefund(order, 11_000));
    }

    private static Task<ServiceRequestScenario> HeldForHostsAsync() =>
        ServiceRequestScenario.CreateAsync(paymentOptions: new SupplierPaymentsOptions { CommissionPercent = 10m, HeldForHosts = true });

    private static async Task<(Guid RequestId, Guid PaymentId)> HeldAsync(ServiceRequestScenario s, bool guaranteed, bool due = false)
    {
        await s.EnablePaymentsAsync();
        var now = s.Clock.GetUtcNow().UtcDateTime;
        var amount = guaranteed ? Price + Guarantee : Price;
        var request = await s.SeedAsync(ServiceRequestStatus.Completato, r =>
        {
            r.PaymentMode = ServiceRequestPaymentMode.Online;
            r.FinalAmountCents = Price;
            r.TakenAt = now;
            r.CompletedAt = now;
        });

        var group = ServiceCharges.HoldTransferGroup(Guid.NewGuid());
        s.Kit.PlatformGateway.AddBlock(IntentId, amount, group);
        var payment = await s.Payments.AddAuthorizedPaymentAsync(
            request,
            new AuthorizedPaymentInput(
                IntentId,
                amount,
                now,
                group,
                [new ServiceRequestPriceLine(ServiceRequestPriceLineKinds.Base, "Pulizia", Price)],
                guaranteed ? Guarantee : 0));
        await s.Db.SaveChangesAsync();
        s.Db.ChangeTracker.Clear();

        await s.Payments.CaptureForTakeAsync(await s.ReadAsync(request.Id));
        if (due)
        {
            var stored = await s.Db.ServiceRequestPayments.SingleAsync(p => p.Id == payment.Id);
            stored.ReleaseAt = now.AddMinutes(-1);
            await s.Db.SaveChangesAsync();
        }

        s.Db.ChangeTracker.Clear();
        return (request.Id, payment.Id);
    }
}
