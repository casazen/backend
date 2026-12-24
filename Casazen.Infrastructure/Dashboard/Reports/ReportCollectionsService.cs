using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Dashboard.Reports;

public sealed class ReportCollectionsService(AppDbContext db, IHostCollectionsReportService collections) : IReportCollectionsService
{
    public async Task<ReportCollectionsView> GetAsync(ReportSuiteContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var today = DateOnly.FromDateTime(context.Today);
        var cash = await CashAsync(context, context.Period, ct);
        var before = context.Comparison is { } comparison ? await CashAsync(context, comparison, ct) : null;
        var balances = await BalancesAsync(context, today, ct);
        var overdue = balances.Where(b => b.DaysOverdue > 0).ToList();
        return new ReportCollectionsView(
            ReportCollectionsRules.FiguresOf(cash),
            before is null ? null : ReportCollectionsRules.FiguresOf(before),
            ReportCollectionsRules.SharesOf(cash.Payments),
            today,
            balances,
            ReportCollectionsRules.AgingOf(balances),
            ReportMath.Money(balances.Sum(b => b.Amount)),
            ReportMath.Money(overdue.Sum(b => b.Amount)),
            overdue.Count,
            overdue.Count(b => b.DaysOverdue > ReportCollectionsRules.LongOverdueDays),
            await IncomingAsync(context, today, ct));
    }

    private IQueryable<Payment> PaymentsOf(ReportSuiteContext context)
    {
        var orgId = context.Scope.OrgId;
        var ids = context.PropertyIds;
        return db.Payments.AsNoTracking().Where(p => p.OrgId == orgId && ids.Contains(p.Booking.PropertyId));
    }

    private async Task<ReportCashFacts> CashAsync(ReportSuiteContext context, HostDashboardPeriod period, CancellationToken ct)
    {
        var rows = await PaymentsOf(context)
            .Where(PaymentCashRules.CollectedBetween(period.From, period.To))
            .Select(p => new { At = p.ProcessedAt ?? p.CreatedAt, p.Amount, p.RefundedAmount, p.Method, p.Booking.Source, p.Booking.CheckOutDate })
            .ToListAsync(ct);

        var orgId = context.Scope.OrgId;
        var ids = context.PropertyIds;
        var from = RomeCalendar.StartOfDayUtc(period.From);
        var until = RomeCalendar.StartOfDayUtc(period.To);
        var refunds = await db.PaymentRefunds.AsNoTracking()
            .Where(r => r.OrgId == orgId && ids.Contains(r.Payment.Booking.PropertyId)
                && r.Status == PaymentRefundStatus.Succeeded && r.CompletedAt >= from && r.CompletedAt < until)
            .GroupBy(_ => 1)
            .Select(g => new { Amount = g.Sum(r => r.Amount), Count = g.Count() })
            .SingleOrDefaultAsync(ct);

        return new ReportCashFacts(
            rows.Select(r => new ReportCashIn(
                RomeCalendar.DateInRome(r.At), DateOnly.FromDateTime(r.CheckOutDate), PaymentCashRules.Collected(r.Amount, r.RefundedAmount), r.Method, r.Source))
                .ToList(),
            refunds?.Amount ?? 0m,
            refunds?.Count ?? 0);
    }

    private async Task<IReadOnlyList<ReportBalance>> BalancesAsync(ReportSuiteContext context, DateOnly today, CancellationToken ct)
    {
        var all = await collections.GetBalancesToCollectAsync(context.Scope, new HostBalancesQuery(), ct);
        var ids = context.PropertyIds.ToHashSet();
        var rows = all.Rows.Where(r => ids.Contains(r.PropertyId) && ReportMath.SameCurrency(r.Currency, context.Currency)).ToList();
        if (rows.Count == 0)
            return [];

        var bookingIds = rows.Select(r => r.BookingId).ToList();
        var details = await db.ReportBookings(context)
            .Where(b => bookingIds.Contains(b.Id))
            .Select(b => new { b.Id, b.Guest.FirstName, b.Guest.LastName, b.PaymentLinkSentAt })
            .ToDictionaryAsync(b => b.Id, ct);
        return ReportCollectionsRules.Ordered(rows.Select(r =>
        {
            var detail = details.GetValueOrDefault(r.BookingId);
            var name = $"{detail?.FirstName} {detail?.LastName}".Trim();
            return new ReportBalance(
                r.BookingId, BookingCodes.Format(r.BookingCode), name.Length == 0 ? null : name, r.PropertyId, r.PropertyName, r.Source, r.CheckIn, r.CheckOut,
                ReportCollectionsRules.DaysOverdue(r.CheckOut, today), r.ToCollect, ReportCollectionsRules.ActionOf(r, today), detail?.PaymentLinkSentAt);
        }));
    }

    // What the card provider already said it will credit, whatever the days chosen above: money on its way has no period.
    private async Task<ReportIncoming> IncomingAsync(ReportSuiteContext context, DateOnly today, CancellationToken ct)
    {
        var after = today.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var rows = await PaymentsOf(context)
            .Where(p => p.StripePaymentIntentId != null && PaymentProviderFeeService.SettledStatuses.Contains(p.Status)
                && p.ProviderNetAmount != null && p.ProviderAvailableOn >= after)
            .Select(p => new { Net = p.ProviderNetAmount!.Value, On = p.ProviderAvailableOn!.Value, Currency = p.ProviderBalanceCurrency ?? p.Booking.Property.Currency })
            .ToListAsync(ct);
        var mine = rows.Where(r => ReportMath.SameCurrency(r.Currency, context.Currency)).ToList();
        return new ReportIncoming(
            ReportMath.Money(mine.Sum(r => r.Net)), mine.Count == 0 ? null : DateOnly.FromDateTime(mine.Max(r => r.On)), mine.Count);
    }
}
