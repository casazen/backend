using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Services;

namespace Casazen.Core.Dashboard.Reports;

public static class ReportChannelRules
{
    /// <summary>
    /// One row for each channel with a stay, sold or lost, in the period. The commission of a stay across the edge of the period is cut by night, as its
    /// revenue; the net per night is on the nights with a price only.
    /// </summary>
    public static (ReportChannelTotals Totals, IReadOnlyList<ReportChannelRow> Rows) RowsOf(
        IReadOnlyCollection<ReportStay> stays,
        IReadOnlyDictionary<Guid, ReportStayCommission> commissions,
        IReadOnlyDictionary<ReportChannel, int> lost,
        HostDashboardPeriod period)
    {
        ArgumentNullException.ThrowIfNull(stays);
        ArgumentNullException.ThrowIfNull(commissions);
        ArgumentNullException.ThrowIfNull(lost);
        ArgumentNullException.ThrowIfNull(period);

        var staysOf = stays.ToLookup(stay => ReportStayRules.ChannelOf(stay.Source));
        var total = stays.Where(stay => stay.HasPrice).Sum(stay => stay.RevenueIn(period.From, period.To));
        var rows = new List<ReportChannelRow>();
        foreach (var channel in Enum.GetValues<ReportChannel>())
        {
            var cancelled = lost.GetValueOrDefault(channel);
            if (!staysOf.Contains(channel) && cancelled == 0)
                continue;

            decimal revenue = 0m, commission = 0m;
            int priced = 0, count = 0, estimated = 0, unknown = 0;
            foreach (var stay in staysOf[channel])
            {
                count++;
                var inside = stay.NightsIn(period.From, period.To);
                if (stay.HasPrice)
                {
                    revenue += stay.RevenueIn(period.From, period.To);
                    priced += inside;
                }

                var kept = commissions.GetValueOrDefault(stay.Id);
                if (kept?.Amount is not { } amount)
                    unknown++;
                else if (stay.Nights > 0)
                    commission += amount * inside / stay.Nights;
                if (kept?.Estimated == true)
                    estimated++;
            }

            var (gross, fee) = (StayNights.Money(revenue), StayNights.Money(commission));
            rows.Add(new ReportChannelRow(
                channel, gross, total > 0m ? revenue / total : 0m, fee, gross - fee, HostPerformanceRules.Adr(gross - fee, priced),
                Rate(cancelled, count), count, estimated, unknown));
        }

        var totals = new ReportChannelTotals(
            rows.Sum(r => r.Revenue),
            rows.Sum(r => r.Commission),
            rows.Sum(r => r.Net),
            total > 0m ? rows.FirstOrDefault(r => r.Channel == ReportChannel.Direct)?.Share ?? 0m : null,
            Rate(lost.Values.Sum(), stays.Count),
            rows.Sum(r => r.EstimatedStays),
            rows.Sum(r => r.UnknownStays));
        return (totals, rows);
    }

    private static decimal? Rate(int cancelled, int kept) => cancelled + kept > 0 ? (decimal)cancelled / (cancelled + kept) : null;
}
