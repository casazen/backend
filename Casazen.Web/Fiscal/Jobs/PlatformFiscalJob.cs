using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.BackgroundJobs;

public sealed class PlatformFiscalJob(IServiceScopeFactory scopes, IFeatureFlags flags, TimeProvider clock, ILogger<PlatformFiscalJob> logger)
{
    [DisableConcurrentExecution(300)]
    public async Task RunAsync(CancellationToken ct)
    {
        if (!flags.IsEnabled(FeatureFlags.PlatformFiscalAutomation)) return;
        await using var listing = scopes.CreateAsyncScope();
        var db = listing.ServiceProvider.GetRequiredService<AppDbContext>();
        var before = clock.GetUtcNow().UtcDateTime.AddMinutes(-1);
        var ids = await db.PlatformInvoices.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(x => x.AutomationKind != null && (x.SdiStatus == PlatformInvoiceSdiStatuses.Queued
                || ((x.SdiStatus == PlatformInvoiceSdiStatuses.Ready || x.SdiStatus == PlatformInvoiceSdiStatuses.Submitted) && x.SdiStatusUpdatedAt < before)))
            .OrderBy(x => x.SdiStatusUpdatedAt).ThenBy(x => x.Id).Select(x => x.Id).Take(100).ToListAsync(ct);
        foreach (var id in ids)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var automation = scope.ServiceProvider.GetRequiredService<PlatformFiscalAutomation>();
                await automation.ProcessAsync(id, ct);
                // Read under the new transaction: a webhook or staff action can run between preparation and dispatch.
                scope.ServiceProvider.GetRequiredService<AppDbContext>().ChangeTracker.Clear();
                await automation.DispatchAsync(id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await db.PlatformInvoices.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
                    .Where(x => x.Id == id && (x.SdiStatus == PlatformInvoiceSdiStatuses.Queued || x.SdiStatus == PlatformInvoiceSdiStatuses.Ready || x.SdiStatus == PlatformInvoiceSdiStatuses.Submitted))
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.SdiStatusUpdatedAt, clock.GetUtcNow().UtcDateTime), ct);
                logger.LogError("Platform invoice {InvoiceId} processing failed ({Error})", id, ex.GetType().Name);
            }
        }
        if (!listing.ServiceProvider.GetRequiredService<ISdiEInvoiceProvider>().IsPreservationConfigured) return;
        var retryBefore = clock.GetUtcNow().UtcDateTime.AddMinutes(-30);
        var delivered = db.PlatformInvoices.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.AutomationKind != null && x.SdiStatus == PlatformInvoiceSdiStatuses.Delivered &&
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

    public async Task ClosePreviousMonthAsync(CancellationToken ct)
    {
        if (!flags.IsEnabled(FeatureFlags.PlatformFiscalAutomation)) return;
        var today = RomeCalendar.DateInRome(clock.GetUtcNow().UtcDateTime);
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PlatformCommissionClosing>().CloseAsync(new DateOnly(today.Year, today.Month, 1).AddMonths(-1), ct);
    }
}
