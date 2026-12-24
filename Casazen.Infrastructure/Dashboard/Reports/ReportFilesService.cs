using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Dashboard.Reports;

public sealed class ReportFilesService(AppDbContext db, ITouristTaxSummaryService touristTax) : IReportFilesService
{
    public async Task<ReportFilesView> GetAsync(ReportSuiteContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        // The summary of the tax is in euros, for all the houses the caller reaches, at most one year long.
        var taxPeriod = new FiscalReportPeriod(context.Query.From, context.Query.To);
        var tax = context.Currency == StayCurrency.Euro && taxPeriod.IsValid
            ? await touristTax.GetSummaryAsync(context.Scope, taxPeriod, ct)
            : null;
        return new ReportFilesView(
            tax?.Total.Owed,
            tax?.Total.Nights ?? 0,
            tax?.Total.Paid,
            tax?.Total.Paid is { } paid ? ReportFileRules.ToPay(tax.Total.Owed, paid) : null,
            await WithheldAsync(context, context.Period, ct),
            context.Comparison is { } comparison ? await WithheldAsync(context, comparison, ct) : null,
            tax is null || tax.PaymentsHidden);
    }

    private async Task<decimal> WithheldAsync(ReportSuiteContext context, HostDashboardPeriod period, CancellationToken ct)
    {
        var orgId = context.Scope.OrgId;
        var ids = context.PropertyIds;
        var amounts = await db.Payments.AsNoTracking()
            .Where(p => p.OrgId == orgId && ids.Contains(p.Booking.PropertyId) && p.WithholdingTaxApplied)
            .Where(PaymentCashRules.CollectedBetween(period.From, period.To))
            .Where(p => p.Amount > 0m)
            // The withholding is the Italian one: an old row of a house elsewhere may still carry it.
            .Where(p => p.Booking.Property.Country == null || p.Booking.Property.Country.Trim() == "" || p.Booking.Property.Country.Trim().ToUpper() == "IT")
            // A refunded part was never income, so the tax withheld on it is not counted: the same share the withholding report uses.
            .Select(p => p.OtaWithholdingTax * (p.Amount - p.RefundedAmount) / p.Amount)
            .ToListAsync(ct);
        return ReportMath.Money(amounts.Sum());
    }
}
