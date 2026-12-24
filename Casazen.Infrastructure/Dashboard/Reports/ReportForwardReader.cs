using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Dashboard.Reports;

public sealed class ReportForwardReader(AppDbContext db, IReportSuiteReader reader) : IReportForwardReader
{
    // Longer than any minimum stay a gap can be too short for: beyond it a gap is never isolated.
    private const int GapMargin = 60;

    public async Task<IReadOnlyList<ReportBooked>> BookedAsync(
        ReportSuiteContext context, IReadOnlyList<HostDashboardPeriod> windows, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(windows);

        var whole = new HostDashboardPeriod(HostDashboardPeriodKind.Custom, windows[0].From, windows[^1].To);
        var stays = await reader.StaysAsync(context, whole, cancellationToken);
        var now = StayNights.FiguresByWindow(stays, [], windows.Select(w => (w.From, w.To)).ToList());

        IReadOnlyList<ReportStay> before = [];
        IReadOnlyList<ReportFigures>? then = null;
        if (context.Query.Compare != ReportComparison.None)
        {
            var yearAgo = new HostDashboardPeriod(HostDashboardPeriodKind.Custom, whole.From.AddYears(-1), whole.To.AddYears(-1));
            var sameDay = RomeCalendar.StartOfDayUtc(context.Today.AddYears(-1).AddDays(1));
            var candidates = await db.ReportBookings(context)
                .Where(ReportStayRules.WasSold())
                .Where(PropertyOccupancy.BookingTakesNightIn(yearAgo.From, yearAgo.To))
                .Where(b => b.CreatedAt < sameDay)
                .ToReportStaysAsync(cancellationToken);
            before = candidates.Where(stay => ReportStayRules.OnBooksAt(stay, sameDay)).ToList();
            if (before.Count > 0)
                then = StayNights.FiguresByWindow(before, [], windows.Select(w => (w.From.AddYears(-1), w.To.AddYears(-1))).ToList());
        }

        return windows.Select((window, index) => new ReportBooked(
            DateOnly.FromDateTime(window.From),
            DateOnly.FromDateTime(window.To.AddDays(-1)),
            now[index].Revenue,
            then?[index].Revenue,
            before.Any(stay => FiscalCopy.IsOtaBookingSource(stay.Source)
                && stay.NightsIn(window.From.AddYears(-1), window.To.AddYears(-1)) > 0))).ToList();
    }

    public async Task<ReportNightsMonth> NextMonthAsync(ReportSuiteContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var month = new DateTime(context.Today.Year, context.Today.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
        var end = month.AddMonths(1);
        var (readFrom, readTo) = (month.AddDays(-GapMargin), end.AddDays(GapMargin));
        var nights = (await reader.NightsAsync(context, new HostDashboardPeriod(HostDashboardPeriodKind.Custom, readFrom, readTo), cancellationToken))
            .ToDictionary(n => n.PropertyId);

        var orgId = context.Scope.OrgId;
        var ids = context.ListedIds;
        var (firstDay, endDay) = (DateOnly.FromDateTime(readFrom), DateOnly.FromDateTime(readTo));
        var minimums = await db.PropertyDayRules.AsNoTracking()
            .Where(r => r.OrgId == orgId && ids.Contains(r.PropertyId) && r.MinNights != null && r.StayDate >= firstDay && r.StayDate < endDay)
            .Select(r => new { r.PropertyId, r.StayDate, MinNights = r.MinNights!.Value })
            .ToDictionaryAsync(r => (r.PropertyId, r.StayDate), r => r.MinNights, cancellationToken);

        var days = Enumerable.Range(0, (end - month).Days).Select(offset => month.AddDays(offset)).ToList();
        var longest = 0;
        var rows = context.Properties.Where(p => p.Listed).Select(property =>
        {
            var of = nights[property.Id];
            var isolated = ReportStayRules.IsolatedNights(
                of, readFrom, readTo,
                night => minimums.TryGetValue((property.Id, DateOnly.FromDateTime(night)), out var min) ? min : property.MinNights ?? 1);
            longest = Math.Max(longest, LongestRun(isolated, days));
            return new ReportNightsRow(property.Id, property.Name, days.Select(day =>
                day < of.Since ? ReportNight.NotYet
                : of.Sold.Contains(day) ? ReportNight.Sold
                : of.Held.Contains(day) ? ReportNight.Held
                : of.Closed.Contains(day) ? ReportNight.Closed
                : isolated.Contains(day) ? ReportNight.Isolated
                : ReportNight.Free).ToList());
        }).ToList();

        int Count(params ReportNight[] kinds) => rows.Sum(row => row.Nights.Count(kinds.Contains));
        return new ReportNightsMonth(
            DateOnly.FromDateTime(month),
            rows.Count * days.Count,
            Count(ReportNight.Free, ReportNight.Isolated),
            Count(ReportNight.Isolated),
            Count(ReportNight.Closed),
            longest,
            rows);
    }

    private static int LongestRun(IReadOnlySet<DateTime> isolated, List<DateTime> days)
    {
        int longest = 0, run = 0;
        foreach (var day in days)
        {
            run = isolated.Contains(day) ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return longest;
    }
}
