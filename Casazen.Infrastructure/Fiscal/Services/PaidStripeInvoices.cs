using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Stripe;

namespace Casazen.Infrastructure.Fiscal.Services;

public static class PaidStripeInvoices
{
    // A paid status alone is not enough: an invoice settled with credits or marked paid out of band brought CasaZen no money to invoice.
    public static async Task<bool> FullyCollectedAsync(Invoice invoice, IStripeBillingService billing, CancellationToken ct = default) =>
        invoice.Status == "paid" && invoice.Total > 0 && invoice.AmountRemaining == 0 && invoice.AmountPaid >= invoice.Total
        && await billing.CollectedInvoiceAmountAsync(invoice.Id, ct) >= invoice.Total;

    public static async Task<Org?> ResolveOrgAsync(AppDbContext db, Invoice invoice, CancellationToken ct = default)
    {
        if (invoice.Metadata?.TryGetValue("orgId", out var orgIdRaw) == true && Guid.TryParse(orgIdRaw, out var orgId))
        {
            var org = await db.Orgs.FirstOrDefaultAsync(o => o.Id == orgId, ct);
            if (org is not null)
                return org;
        }

        var customerId = invoice.CustomerId;
        if (!string.IsNullOrWhiteSpace(customerId))
        {
            var org = await db.Orgs.FirstOrDefaultAsync(o => o.StripeCustomerId == customerId, ct);
            if (org is not null)
                return org;
        }

        var subscriptionId = invoice.Parent?.SubscriptionDetails?.SubscriptionId;
        return string.IsNullOrWhiteSpace(subscriptionId)
            ? null
            : await db.Orgs.FirstOrDefaultAsync(o => o.SubscriptionId == subscriptionId, ct);
    }
}
