using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Dashboard.Reports;

public sealed class ReportOccupancyService(IReportSuiteReader reader, IReportForwardReader forward) : IReportOccupancyService
{
    private static readonly (int From, int? To)[] Lengths = [(1, 2), (3, 4), (5, 7), (8, null)];

    public async Task<ReportOccupancy> GetAsync(ReportSuiteContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var figures = await ReportMoneyFigures.ReadAsync(reader, context, cancellationToken);
        var (unit, buckets) = ReportSuitePeriods.BucketsOf(context);
        var byProperty = figures.Nights
            .Select(nights => (nights.PropertyId, StayNights.FiguresOf([], [nights], context.Period.From, context.Period.To).OccupancyRate))
            .Where(row => row.OccupancyRate is not null)
            .Join(context.Properties, row => row.PropertyId, p => p.Id, (row, p) => new ReportOccupancyProperty(p.Id, p.Name, row.OccupancyRate!.Value))
            .OrderByDescending(row => row.OccupancyRate)
            .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new ReportOccupancy(
            MeasuresOf(figures.Current),
            figures.Previous is { } previous ? MeasuresOf(previous) : null,
            await forward.NextMonthAsync(context, cancellationToken),
            byProperty.Count > 1 ? byProperty[0] : null,
            byProperty.Count > 1 ? byProperty[^1] : null,
            unit == HostOverviewSeriesUnit.Month,
            buckets.Select(bucket => new ReportOccupancyBucket(
                DateOnly.FromDateTime(bucket.From),
                DateOnly.FromDateTime(bucket.To.AddDays(-1)),
                ReportMoneyFigures.DaysLeft(bucket, context.Today),
                StayNights.FiguresOf([], figures.Nights, bucket.From, bucket.To).OccupancyRate,
                bucket.ComparisonFrom is { } from && bucket.ComparisonTo is { } to
                    ? StayNights.FiguresOf([], figures.NightsBefore, from, to).OccupancyRate
                    : null)).ToList(),
            Lengths.Select(range => new ReportStayLength(
                range.From, range.To, figures.Stays.Count(stay => stay.Nights >= range.From && (range.To is not { } last || stay.Nights <= last)))).ToList());
    }

    private static ReportOccupancyMeasures MeasuresOf(ReportFigures figures) => new(figures.SoldNights, figures.AvailableNights, figures.OccupancyRate);
}
