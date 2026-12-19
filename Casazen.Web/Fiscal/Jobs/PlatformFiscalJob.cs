using Casazen.Infrastructure.External.Sdi;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Fiscal.Services;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.BackgroundJobs;

public sealed class PlatformFiscalJob(IServiceScopeFactory scopes, IFeatureFlags flags, TimeProvider clock, ILogger<PlatformFiscalJob> logger)
{
    public const string ReconcileJobId = "platform-invoices-reconcile";

    [DisableConcurrentExecution(300)]
    public async Task RunAsync(CancellationToken ct)
    {
        if (!flags.IsEnabled(FeatureFlags.PlatformFiscalAutomation)) return;
        await using var listing = scopes.CreateAsyncScope();
        var db = listing.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = clock.GetUtcNow().UtcDateTime;
        var before = now.AddMinutes(-3);
        var reconcileBefore = now.AddMinutes(-30);
        var sending = flags.IsEnabled(FeatureFlags.StaffConsole) && flags.IsEnabled(FeatureFlags.SdiSubmission);
        // Unapproved imports and drafts stay out of the network queue, even when a token is added later.
        var queue = db.PlatformInvoices.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
        var ids = await queue.AsNoTracking().Where(x => x.ApprovedSandbox != null && x.ApprovedAt != null &&
            ((sending && x.DispatchState == "approved" && x.SdiStatus == PlatformInvoiceSdiStatuses.Ready)
                || (x.SdiStatus == PlatformInvoiceSdiStatuses.Submitted && x.SdiStatusUpdatedAt < before)
                || (x.DispatchState == "sending" && x.SdiStatusUpdatedAt < before)
                || (x.DispatchState == "uncertain" && x.SdiStatusUpdatedAt < reconcileBefore)))
            .OrderBy(x => x.SdiStatusUpdatedAt).ThenBy(x => x.Id).Take(100)
            .Select(x => new { x.Id, x.DispatchState }).ToListAsync(ct);
        foreach (var item in ids)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var dispatch = scope.ServiceProvider.GetRequiredService<PlatformInvoiceDispatch>();
                if (item.DispatchState == "approved") await dispatch.SendApprovedAsync(item.Id, ct);
                else await dispatch.RefreshAsync(item.Id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await queue.Where(x => x.Id == item.Id && x.DispatchState == item.DispatchState)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.SdiStatusUpdatedAt, clock.GetUtcNow().UtcDateTime), ct);
                logger.LogError("Platform invoice {InvoiceId} processing failed ({Error})", item.Id, ex.GetType().Name);
            }
        }

        var archive = listing.ServiceProvider.GetService<SdiPreservationClient>();
        if (archive?.IsConfigured == true &&
            (await listing.ServiceProvider.GetRequiredService<PlatformBillingSettingsService>().GetAsync(ct)).Settings.Preservation == "external")
        {
            var pending = await queue.AsNoTracking().Where(x => x.ApprovedSandbox == false && x.ApprovedAt != null
                && x.SdiStatus == PlatformInvoiceSdiStatuses.Delivered && x.SdiTransmissionId != null
                && x.SdiPreservationReceipt == null && (x.SdiPreservationAttemptedAt == null || x.SdiPreservationAttemptedAt < reconcileBefore))
                .OrderBy(x => x.SdiPreservationAttemptedAt ?? x.SdiStatusUpdatedAt).Take(100).Select(x => x.Id).ToListAsync(ct);
            foreach (var id in pending)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<PlatformInvoiceDispatch>().PreserveAsync(id, archive, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    await queue.Where(x => x.Id == id && x.SdiPreservationReceipt == null)
                        .ExecuteUpdateAsync(set => set.SetProperty(x => x.SdiPreservationAttemptedAt, now), ct);
                    logger.LogError("Platform invoice {InvoiceId} preservation failed ({Error})", id, ex.GetType().Name);
                }
            }
        }

        // Continue reading outcomes for documents already submitted through the old channel.
        if (!listing.ServiceProvider.GetRequiredService<ISdiEInvoiceProvider>().IsConfigured) return;
        var previous = await queue.AsNoTracking().Where(x => x.ApprovedSandbox == null && x.AutomationKind != null
            && x.SdiStatus == PlatformInvoiceSdiStatuses.Submitted && x.SdiStatusUpdatedAt < before)
            .OrderBy(x => x.SdiStatusUpdatedAt).Select(x => x.Id).Take(100).ToListAsync(ct);
        foreach (var id in previous)
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<PlatformFiscalAutomation>().DispatchAsync(id, ct, pollOnly: true);
        }
        if (!listing.ServiceProvider.GetRequiredService<ISdiEInvoiceProvider>().IsPreservationConfigured) return;
        var retryBefore = clock.GetUtcNow().UtcDateTime.AddMinutes(-30);
        var delivered = db.PlatformInvoices.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.ApprovedSandbox == null && x.AutomationKind != null && x.SdiStatus == PlatformInvoiceSdiStatuses.Delivered &&
                x.SdiTransmissionId != null && x.SdiPreservationReceipt == null);
        var deposits = await delivered.AsNoTracking()
            .Where(x => x.SdiPreservationAttemptedAt == null || x.SdiPreservationAttemptedAt < retryBefore)
            .OrderBy(x => x.SdiPreservationAttemptedAt ?? x.SdiStatusUpdatedAt).ThenBy(x => x.Id)
            .Select(x => x.Id).Take(100).ToListAsync(ct);
        foreach (var id in deposits)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<PlatformFiscalAutomation>().PreserveAsync(id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await delivered.Where(x => x.Id == id)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.SdiPreservationAttemptedAt, clock.GetUtcNow().UtcDateTime), ct);
                logger.LogError("Platform invoice {InvoiceId} preservation failed ({Error})", id, ex.GetType().Name);
            }
        }
    }

    [DisableConcurrentExecution(600)]
    public async Task ReconcileStripeInvoicesAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PlatformInvoiceReconciliation>().RunAsync(ct);
    }

    public async Task ClosePreviousMonthAsync(CancellationToken ct)
    {
        if (!flags.IsEnabled(FeatureFlags.PlatformFiscalAutomation)) return;
        var today = RomeCalendar.DateInRome(clock.GetUtcNow().UtcDateTime);
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PlatformCommissionClosing>().CloseAsync(new DateOnly(today.Year, today.Month, 1).AddMonths(-1), ct);
    }
}
