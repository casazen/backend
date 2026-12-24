using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Payments.Contracts;
using Casazen.Core.Payments.Services;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Dashboard.Reports;

public sealed class ReportOverviewService(
    IReportSuiteReader reader,
    IReportForwardReader forward,
    IReportCommissionReader commissions,
    IReportAgencyShareReader agencyShares,
    IReportRatingsReader ratings,
    IPaymentReceivablesService receivables) : IReportOverviewService
{
    private const int BookedMonths = 3;

    private const decimal WorthALookPercent = -5m;

    private const int OverdueDays = 30;

    public async Task<ReportOverview> GetAsync(ReportSuiteContext context, bool ownersHidden, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var figures = await ReportMoneyFigures.ReadAsync(reader, context, cancellationToken);
        var (byMonth, buckets) = figures.Buckets();
        var share = ownersHidden ? null : await agencyShares.AgencyShareAsync(context, context.Period, cancellationToken);
        var shareBefore = !ownersHidden && context.Comparison is { } before ? await agencyShares.AgencyShareAsync(context, before, cancellationToken) : null;
        var nextMonth = new DateTime(context.Today.Year, context.Today.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
        var booked = await forward.BookedAsync(
            context, [new HostDashboardPeriod(HostDashboardPeriodKind.Custom, nextMonth, nextMonth.AddMonths(BookedMonths))], cancellationToken);
        var channels = ReportChannelFigures.SharesOf(context, figures.Stays, figures.StaysBefore);
        var nights = await forward.NextMonthAsync(context, cancellationToken);

        return new ReportOverview(
            ReportMeasures.Of(figures.Current),
            figures.Previous is { } previous ? ReportMeasures.Of(previous) : null,
            share is null ? null : new ReportAgencyAmount(share.Amount, share.Estimated),
            shareBefore?.Amount,
            booked[0],
            byMonth,
            buckets,
            channels,
            await DirectGrowthAsync(figures, channels, cancellationToken),
            figures.ByProperty(await ratings.RatingsAsync(context, context.Period, cancellationToken)),
            new ReportWatch(
                BelowOf(figures),
                nights.Isolated > 0 ? new ReportIsolatedNights(nights.Month, nights.Isolated, nights.LongestGap) : null,
                await OverdueAsync(context, cancellationToken)));
    }

    private async Task<ReportDirectGrowth?> DirectGrowthAsync(
        ReportMoneyFigures figures, IReadOnlyList<ReportChannelShare> channels, CancellationToken cancellationToken)
    {
        var direct = channels.Single(c => c.Channel == ReportChannel.Direct);
        if (direct.PreviousShare is not { } before || direct.Share <= before)
            return null;

        var context = figures.Context;
        var known = await commissions.CommissionsAsync(context, context.Period, cancellationToken);
        decimal kept = 0m, sold = 0m;
        foreach (var stay in figures.Stays.Where(s => ReportStayRules.ChannelOf(s.Source) != ReportChannel.Direct && s.HasPrice))
        {
            if (known.GetValueOrDefault(stay.Id)?.Amount is not { } amount)
                continue;
            kept += amount;
            sold += stay.Price;
        }

        var points = direct.Share - before;
        decimal? saved = sold > 0m && kept > 0m ? StayNights.Money(points * figures.Current.Revenue * kept / sold) : null;
        return new ReportDirectGrowth(points, saved);
    }

    /// <summary>Only the days already passed: a year still to fill would put every property below the one before.</summary>
    private static ReportPropertyBelow? BelowOf(ReportMoneyFigures figures)
    {
        var context = figures.Context;
        var (from, to) = (context.Period.From, Min(context.Period.To, context.Today.AddDays(1)));
        if (context.Comparison is not { } before || to <= from)
            return null;

        var toBefore = to == context.Period.To ? before.To
            : context.Query.Compare == ReportComparison.Year ? to.AddYears(-1)
            : Min(before.To, before.From + (to - from));
        var staysOf = figures.Stays.ToLookup(s => s.PropertyId);
        var staysBeforeOf = figures.StaysBefore.ToLookup(s => s.PropertyId);
        var nightsOf = figures.Nights.ToLookup(n => n.PropertyId);
        var below = context.Properties
            .Where(p => p.Listed && p.Since <= before.From)
            .Select(property =>
            {
                var now = StayNights.FiguresOf(staysOf[property.Id], nightsOf[property.Id], from, to);
                var then = StayNights.FiguresOf(staysBeforeOf[property.Id], [], before.From, toBefore);
                return (property, now, Change: then.Revenue > 0m ? (now.Revenue - then.Revenue) / then.Revenue * 100m : (decimal?)null);
            })
            .Where(row => row.Change <= WorthALookPercent)
            .OrderBy(row => row.Change)
            .ToList();
        return below.Count == 0
            ? null
            : new ReportPropertyBelow(
                below[0].property.Id, below[0].property.Name, Math.Round(below[0].Change!.Value, 1), below[0].now.OccupancyRate, below.Count);
    }

    private async Task<ReportOverdue?> OverdueAsync(ReportSuiteContext context, CancellationToken cancellationToken)
    {
        var limit = DateOnly.FromDateTime(context.Today).AddDays(-OverdueDays);
        var ids = context.PropertyIds.ToHashSet();
        var due = new List<PaymentReceivable>();
        for (var page = 1; ; page++)
        {
            // The oldest come first, so the first row of the last thirty days ends the reading.
            var list = await receivables.ListAsync(
                context.Scope, new PaymentReceivableQuery(null, PaymentReceivableFilter.Overdue, page, PaymentReceivableQuery.MaxPageSize), cancellationToken);
            due.AddRange(list.Items.Where(r => r.DueDate < limit && r.Currency == context.Currency && ids.Contains(r.PropertyId)));
            if (list.Items.Count < PaymentReceivableQuery.MaxPageSize || list.Items[^1].DueDate >= limit)
                break;
        }

        return due.Count == 0
            ? null
            : new ReportOverdue(StayNights.Money(due.Sum(r => r.Amount)), due.Select(r => r.BookingId).Distinct().Count(), OverdueDays);
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
}
