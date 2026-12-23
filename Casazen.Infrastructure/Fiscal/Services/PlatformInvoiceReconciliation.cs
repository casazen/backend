using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Fiscal.External;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Fiscal.Services;

public sealed class PlatformInvoiceReconciliation(
    AppDbContext db,
    IStripeBillingService billing,
    IPlatformInvoiceService invoices,
    IStripePaidInvoiceReader reader,
    IFeatureFlags flags,
    TimeProvider clock,
    ILogger<PlatformInvoiceReconciliation> logger)
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(60);

    // Stripe retries a webhook for three days. Before that the invoice.paid event may still arrive, and it must find the invoice
    // unrecorded to reactivate the subscription, so only invoices paid earlier than this are taken here.
    public static readonly TimeSpan WebhookRetries = TimeSpan.FromDays(3);

    public async Task<int> RunAsync(CancellationToken ct)
    {
        if (!flags.IsEnabled(FeatureFlags.PlatformChargeInvoices))
            return 0;
        var now = clock.GetUtcNow().UtcDateTime;
        var settled = now - WebhookRetries;
        var recorded = 0;
        await foreach (var invoice in reader.ListPaidSinceAsync(now - Window, ct))
        {
            var preview = AgencyPilot.IsPreview(invoice);
            if (invoice.StatusTransitions?.PaidAt is not { } paidAt || paidAt > settled || await KnownAsync(invoice.Id, ct)
                || (!preview && !await PaidStripeInvoices.FullyCollectedAsync(invoice, billing, ct)))
                continue;
            var org = await PaidStripeInvoices.ResolveOrgAsync(db, invoice, ct);
            if (org is null)
            {
                logger.LogWarning("Paid Stripe invoice {InvoiceId} matches no organization: not recorded", invoice.Id);
                continue;
            }

            if (preview && !AgencyPilot.Matches(invoice, org))
                continue;
            var bill = await invoices.RecordPaidInvoiceAsync(invoice, org, ct);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
                if (await KnownAsync(invoice.Id, ct))
                    continue;
                throw;
            }
            db.ChangeTracker.Clear();
            recorded++;
            logger.LogWarning("Paid Stripe invoice {InvoiceId} of org {OrgId} had no platform invoice: recorded by the reconciliation", invoice.Id, org.Id);
            if (bill.SdiStatus == PlatformInvoiceSdiStatuses.Pending)
                await invoices.SubmitToSdiAsync(bill.Id, ct);
        }
        return recorded;
    }

    private Task<bool> KnownAsync(string invoiceId, CancellationToken ct) =>
        db.PlatformInvoices.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking().AnyAsync(i => i.StripeInvoiceId == invoiceId, ct);
}
