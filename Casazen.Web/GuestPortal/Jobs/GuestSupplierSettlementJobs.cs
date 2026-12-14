using Casazen.Core.Entities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.GuestPortal;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Stripe;

namespace Casazen.Web.BackgroundJobs;

public sealed class GuestSupplierPayoutJob(GuestSupplierPayouts payouts, IConfiguration configuration)
{
    [DisableConcurrentExecution(300)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        if (!GuestSupplierPayouts.Enabled(configuration)) return;
        foreach (var id in await payouts.DueOrders().Take(100).ToListAsync(ct))
            await payouts.ReleaseAsync(id, ct);
    }
}

public sealed class GuestSupplierAdjustmentJob(AppDbContext db, GuestSupplierCheckout checkout,
    IConfiguration configuration, ILogger<GuestSupplierAdjustmentJob> logger)
{
    [DisableConcurrentExecution(300)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        if (!GuestSupplierCheckout.Enabled(configuration)) return;
        Guid? after = null;
        while (!ct.IsCancellationRequested)
        {
            var batch = await db.GuestSupplierOrders.Where(x => x.StripeSandbox &&
                    (x.RefundStatus == "processing" || x.RefundStatus == "retrying" || x.BankDisputeStatus == "recovery_pending") &&
                    (after == null || x.Id.CompareTo(after.Value) > 0))
                .OrderBy(x => x.Id).Take(50).ToListAsync(ct);
            if (batch.Count == 0) return;
            foreach (var order in batch)
            {
                try
                {
                    if (order.BankDisputeStatus == "recovery_pending") await checkout.RecoverTransfersAsync(order, ct);
                    if (order.RefundStatus is "processing" or "retrying") await checkout.ReconcileRefundAsync(order, ct);
                }
                catch (StripeException ex)
                {
                    logger.LogWarning("Guest order {OrderId} adjustment awaits Stripe reconciliation ({StripeCode})", order.Id, ex.StripeError?.Code);
                }
            }
            after = batch[^1].Id;
            db.ChangeTracker.Clear();
        }
    }
}

/// <summary>Cancel unaccepted test intents when their requested service time passes, even if the guest has closed the portal.</summary>
public sealed class GuestSupplierStripeExpiryJob(
    AppDbContext db, GuestSupplierCheckout checkout, IConfiguration configuration, TimeProvider clock,
    ILogger<GuestSupplierStripeExpiryJob> logger)
{
    [DisableConcurrentExecution(300)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        if (!GuestSupplierCheckout.Enabled(configuration)) return;
        var now = clock.GetUtcNow().UtcDateTime;
        var pending = await db.GuestSupplierOrders
            .Where(x => x.StripeSandbox && (x.State == GuestSupplierOrderState.PaymentProcessing ||
                (x.State == GuestSupplierOrderState.Authorized && x.StripeCaptureBefore <= now) ||
                (x.RequestedFor <= now && (x.State == GuestSupplierOrderState.Quoted || x.State == GuestSupplierOrderState.Authorized ||
                    x.State == GuestSupplierOrderState.CardSaved || x.State == GuestSupplierOrderState.PaymentFailed ||
                    x.State == GuestSupplierOrderState.PaymentActionRequired))))
            .OrderBy(x => x.RequestedFor).Take(100).ToListAsync(ct);
        foreach (var order in pending)
        {
            try
            {
                if (order.RequestedFor > now || order.State == GuestSupplierOrderState.PaymentProcessing)
                    await checkout.ReconcileAsync(order, ct);
                else
                    await checkout.SupplierActionAsync(order, "decline", ct);
            }
            catch (StripeException ex)
            {
                logger.LogWarning("Guest order {OrderId} expiry will retry, Stripe code {StripeCode}", order.Id, ex.StripeError?.Code);
            }
        }
    }
}
