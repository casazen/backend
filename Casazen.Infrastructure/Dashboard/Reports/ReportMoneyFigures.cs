using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Dashboard.Reports;

/// <summary>The stays and the nights of a period and of the one it is compared with, read once and cut as each view needs.</summary>
internal sealed record ReportMoneyFigures(
    ReportSuiteContext Context,
    IReadOnlyList<ReportStay> Stays,
    IReadOnlyList<ReportPropertyNights> Nights,
    IReadOnlyList<ReportStay> StaysBefore,
    IReadOnlyList<ReportPropertyNights> NightsBefore)
{
    public ReportFigures Current => StayNights.FiguresOf(Stays, Nights, Context.Period.From, Context.Period.To);

    public ReportFigures? Previous => Context.Comparison is { } before
        ? StayNights.FiguresOf(StaysBefore, NightsBefore, before.From, before.To)
        : null;

    public static async Task<ReportMoneyFigures> ReadAsync(
        Casazen.Core.Dashboard.Contracts.IReportSuiteReader reader, ReportSuiteContext context, CancellationToken cancellationToken)
    {
        var stays = await reader.StaysAsync(context, context.Period, cancellationToken);
        var nights = await reader.NightsAsync(context, context.Period, cancellationToken);
        return context.Comparison is { } before
            ? new(context, stays, nights, await reader.StaysAsync(context, before, cancellationToken), await reader.NightsAsync(context, before, cancellationToken))
            : new(context, stays, nights, [], []);
    }

    public (bool ByMonth, IReadOnlyList<ReportMoneyBucket> Buckets) Buckets()
    {
        var (unit, buckets) = ReportSuitePeriods.BucketsOf(Context);
        var now = StayNights.FiguresByWindow(Stays, Nights, buckets.Select(b => (b.From, b.To)).ToList());
        var before = Context.Comparison is null
            ? null
            : StayNights.FiguresByWindow(StaysBefore, NightsBefore, buckets.Select(b => (b.ComparisonFrom!.Value, b.ComparisonTo!.Value)).ToList());
        return (unit == HostOverviewSeriesUnit.Month, buckets.Select((bucket, index) => new ReportMoneyBucket(
            DateOnly.FromDateTime(bucket.From),
            DateOnly.FromDateTime(bucket.To.AddDays(-1)),
            DaysLeft(bucket, Context.Today),
            now[index].Revenue,
            before?[index].Revenue,
            now[index].Adr,
            before?[index].Adr)).ToList());
    }

    public IReadOnlyList<ReportPropertyRow> ByProperty(IReadOnlyDictionary<Guid, decimal>? ratings = null)
    {
        var staysOf = Stays.ToLookup(s => s.PropertyId);
        var staysBeforeOf = StaysBefore.ToLookup(s => s.PropertyId);
        var nightsOf = Nights.ToLookup(n => n.PropertyId);
        return Context.Properties
            .Where(p => p.Listed || staysOf.Contains(p.Id) || staysBeforeOf.Contains(p.Id))
            .Select(property =>
            {
                var now = StayNights.FiguresOf(staysOf[property.Id], nightsOf[property.Id], Context.Period.From, Context.Period.To);
                decimal? before = Context.Comparison is { } days && staysBeforeOf.Contains(property.Id)
                    ? StayNights.FiguresOf(staysBeforeOf[property.Id], [], days.From, days.To).Revenue
                    : null;
                return new ReportPropertyRow(
                    property.Id, property.Name, now.Revenue, before, now.OccupancyRate, now.Adr, now.RevPar, now.StayCount,
                    ratings is not null && ratings.TryGetValue(property.Id, out var rating) ? rating : null);
            })
            .OrderByDescending(row => row.Revenue)
            .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The days of the bucket after today: today's night is counted as passed.</summary>
    public static int DaysLeft(ReportBucket bucket, DateTime today) =>
        Math.Max(0, (bucket.To - (bucket.From > today ? bucket.From : today.AddDays(1))).Days);
}
