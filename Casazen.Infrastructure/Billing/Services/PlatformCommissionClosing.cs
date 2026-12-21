using System.Globalization;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Fiscal;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External.Sdi;
using Casazen.Infrastructure.GuestPortal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Casazen.Infrastructure.Services;

public sealed record CommissionMovement(string Source, Guid Reference, DateOnly Date, long CommissionCents, Guid SupplierOrgId, string Currency, Guid? GuaranteePayerOrgId = null);

public sealed class PlatformCommissionClosing(AppDbContext db, ISupplierPaymentAdminService payments, TimeProvider clock, IConfiguration config, IFeatureFlags flags, IHostEnvironment? environment = null)
{
    public async Task<int> CloseAsync(DateOnly month, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var today = RomeCalendar.DateInRome(now);
        if (!flags.IsEnabled(FeatureFlags.PlatformFiscalAutomation) || month.Day != 1 || month.AddMonths(1) > today)
            return 0;
        var period = month.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.PlatformCommissionMonth, period));
        var report = await payments.ExportCommissionsAsync(month.Year, month.Month, ct);
        var exported = report.Rows.Where(r => r.CommissionCents != 0).ToList();
        var paymentIds = exported.Select(r => r.PaymentId).Distinct().ToList();
        // The guarantee is added to the supplier's price and paid by the host or agency: CasaZen invoices it to them, not to the supplier.
        var guaranteed = (await db.ServiceRequestPayments.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(p => paymentIds.Contains(p.Id) && p.Guaranteed && p.PayerOrgId != null)
            .Select(p => new { p.Id, p.PayerOrgId }).ToListAsync(ct)).ToDictionary(p => p.Id, p => p.PayerOrgId);
        var rows = exported.Select(r => new CommissionMovement(r.Type, r.PaymentId, r.Date, r.CommissionCents, r.SupplierOrgId,
            r.Currency.ToUpperInvariant(), guaranteed.GetValueOrDefault(r.PaymentId))).ToList();
        var start = RomeCalendar.StartOfDayUtc(month);
        var end = RomeCalendar.StartOfDayUtc(month.AddMonths(1));
        var sandbox = environment != null && OpenapiSdiClient.IsSandbox(environment, config);
        var orders = await db.GuestSupplierOrders.AsNoTracking().Where(x => !x.HostOrigin && x.StripeReleasedAt >= start && x.StripeReleasedAt < end
            && x.StripeSandbox == sandbox && x.StripeLive != sandbox && x.StripePaymentIntentId != null && x.CommissionCents > 0).ToListAsync(ct);
        var pending = new HashSet<(Guid Supplier, string Currency)>();
        foreach (var order in orders)
        {
            if (GuestSupplierRefunds.BlocksPayout(order) || order.State is not (GuestSupplierOrderState.Released or GuestSupplierOrderState.Resolved or GuestSupplierOrderState.Completed))
            {
                pending.Add((order.SupplierOrgId, order.Currency.ToUpperInvariant()));
                continue;
            }
            var amount = GuestSupplierPayouts.Split(order, order.StripeCardFeeCents ?? 0, order.BankLossCents).Platform;
            if (amount != 0)
                rows.Add(new("guest_payout", order.Id, RomeCalendar.DateInRome(order.StripeReleasedAt!.Value),
                    amount, order.SupplierOrgId, order.Currency.ToUpperInvariant()));
        }

        var count = 0;
        foreach (var group in rows.GroupBy(row => new { OrgId = row.GuaranteePayerOrgId ?? row.SupplierOrgId, Guarantee = row.GuaranteePayerOrgId != null, row.Currency }))
        {
            // Defer the whole supplier/currency bucket so resolving a dispute never leaves part of the month outside its invoice.
            if (!group.Key.Guarantee && pending.Contains((group.Key.OrgId, group.Key.Currency))) continue;
            var key = PlatformCommissionKeys.For(month, group.Key.OrgId, group.Key.Currency, group.Key.Guarantee);
            var net = group.Sum(row => row.CommissionCents) / 100m;
            if (net == 0 || await db.PlatformInvoices.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AnyAsync(x => x.CommissionKey == key, ct)) continue;
            db.PlatformInvoices.Add(new()
            {
                AutomationKind = "commission",
                CommissionKey = key,
                OrgId = group.Key.OrgId,
                Currency = group.Key.Currency,
                CommissionAmount = net,
                VatTreatment = "unclassified",
                CreatedAt = now,
                SdiStatusUpdatedAt = now,
                SdiStatus = PlatformInvoiceSdiStatuses.Queued,
                SourceSnapshot = JsonSerializer.Serialize(group.ToList()),
            });
            count++;
        }
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return count;
    }
}
