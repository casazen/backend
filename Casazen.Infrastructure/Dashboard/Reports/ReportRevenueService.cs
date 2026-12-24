using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Dashboard.Reports;

public sealed class ReportRevenueService(AppDbContext db, IReportSuiteReader reader, IReportForwardReader forward) : IReportRevenueService
{
    private const int BookedMonths = 6;

    private const int PickupDays = 7;

    public async Task<ReportRevenue> GetAsync(ReportSuiteContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var figures = await ReportMoneyFigures.ReadAsync(reader, context, cancellationToken);
        var (byMonth, buckets) = figures.Buckets();
        var nextMonth = new DateTime(context.Today.Year, context.Today.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
        var months = Enumerable.Range(0, BookedMonths)
            .Select(offset => new HostDashboardPeriod(HostDashboardPeriodKind.Custom, nextMonth.AddMonths(offset), nextMonth.AddMonths(offset + 1)))
            .ToList();

        return new ReportRevenue(
            ReportMeasures.Of(figures.Current),
            figures.Previous is { } previous ? ReportMeasures.Of(previous) : null,
            ReportStayStatistics.AveragesOf(figures.Stays),
            context.Comparison is null ? null : ReportStayStatistics.AveragesOf(figures.StaysBefore),
            await LostAsync(context, context.Period, cancellationToken),
            context.Comparison is { } before ? await LostAsync(context, before, cancellationToken) : null,
            byMonth,
            buckets,
            figures.ByProperty(),
            await forward.BookedAsync(context, months, cancellationToken),
            ReportStayStatistics.WeekPartOf(figures.Stays, figures.Nights, context.Period, weekend: true),
            ReportStayStatistics.WeekPartOf(figures.Stays, figures.Nights, context.Period, weekend: false),
            await PickupAsync(context, cancellationToken));
    }

    private async Task<ReportLostStays> LostAsync(ReportSuiteContext context, HostDashboardPeriod period, CancellationToken cancellationToken)
    {
        var lost = await db.ReportBookings(context)
            .Where(ReportStayRules.IsLostStay())
            .Where(PropertyOccupancy.BookingTakesNightIn(period.From, period.To))
            .ToReportStaysAsync(cancellationToken);
        return new ReportLostStays(StayNights.Money(lost.Sum(stay => stay.RevenueIn(period.From, period.To))), lost.Count);
    }

    private async Task<ReportPickup> PickupAsync(ReportSuiteContext context, CancellationToken cancellationToken)
    {
        var first = context.Today.AddDays(1 - PickupDays);
        var since = RomeCalendar.StartOfDayUtc(first);
        var stays = await db.ReportBookings(context)
            .Where(ReportStayRules.WasSold())
            .Where(b => b.CreatedAt >= since || (b.Status == BookingStatus.Cancelled && b.CancelledAt >= since))
            .ToReportStaysAsync(cancellationToken);
        return new ReportPickup(
            DateOnly.FromDateTime(first),
            DateOnly.FromDateTime(context.Today),
            stays.Any(stay => FiscalCopy.IsOtaBookingSource(stay.Source)),
            ReportStayStatistics.PickupOf(stays, context.Properties, since));
    }
}
