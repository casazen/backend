using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.BackgroundJobs;

public sealed class SupplierFreeInvoiceJob(AppDbContext db, IServiceScopeFactory scopes, IFeatureFlags flags,
    TimeProvider clock, ILogger<SupplierFreeInvoiceJob> logger)
{
    [DisableConcurrentExecution(JobLockTimeouts.FrequentSeconds)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        if (!flags.IsEnabled(FeatureFlags.FiscalDocumentIssuance)) return;
        var send = flags.IsEnabled(FeatureFlags.SdiSubmission);
        var now = clock.GetUtcNow().UtcDateTime;
        // Discover only due identifiers system-wide. Load the protected document inside its own tenant scope.
        var due = await db.SupplierFreeInvoices.AsNoTracking().IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(d => d.NextAttemptAt <= now && (send || d.Status == "submitted"))
            .OrderBy(d => d.NextAttemptAt).ThenBy(d => d.Id).Take(100).Select(d => new { d.OrgId, d.Id }).ToListAsync(ct);
        foreach (var item in due)
        {
            ct.ThrowIfCancellationRequested();
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            services.GetRequiredService<IBackgroundTenantScope>().EnterOrg(item.OrgId);
            try
            {
                await services.GetRequiredService<SupplierFreeInvoiceService>().ProcessAsync(item.OrgId, item.Id, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Supplier invoice {InvoiceId} processing failed ({ErrorType})", item.Id, ex.GetType().Name);
            }
        }
    }
}
