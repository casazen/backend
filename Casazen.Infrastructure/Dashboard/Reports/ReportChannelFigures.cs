using Casazen.Core.Dashboard.Reports;

namespace Casazen.Infrastructure.Dashboard.Reports;

internal static class ReportChannelFigures
{
    public static IReadOnlyList<ReportChannelShare> SharesOf(
        ReportSuiteContext context, IEnumerable<ReportStay> stays, IEnumerable<ReportStay> staysBefore)
    {
        var now = RevenueOf(stays, context.Period.From, context.Period.To);
        var before = context.Comparison is { } days ? RevenueOf(staysBefore, days.From, days.To) : null;
        return Enum.GetValues<ReportChannel>()
            .Select(channel => new ReportChannelShare(
                channel, StayNights.Money(now[channel]), ShareOf(now, channel) ?? 0m, before is null ? null : ShareOf(before, channel)))
            .ToList();
    }

    /// <summary>Null when there was no revenue at all: nothing has a share of nothing.</summary>
    private static decimal? ShareOf(Dictionary<ReportChannel, decimal> revenue, ReportChannel channel)
    {
        var total = revenue.Values.Sum();
        return total > 0m ? revenue[channel] / total : null;
    }

    private static Dictionary<ReportChannel, decimal> RevenueOf(IEnumerable<ReportStay> stays, DateTime from, DateTime to)
    {
        var of = stays.Where(s => s.HasPrice).ToLookup(s => ReportStayRules.ChannelOf(s.Source), s => s.RevenueIn(from, to));
        return Enum.GetValues<ReportChannel>().ToDictionary(channel => channel, channel => of[channel].Sum());
    }
}
