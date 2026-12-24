using Casazen.Core.Authorization;
using Casazen.Core.Services;

namespace Casazen.Core.Dashboard.Reports;

public enum ReportComparison
{
    None,
    Year,
    Previous,
}

/// <param name="PropertyIds">Empty for every property the caller reaches.</param>
public sealed record ReportSuiteQuery(
    DateOnly From,
    DateOnly To,
    ReportComparison Compare,
    IReadOnlyList<Guid> PropertyIds,
    string? Currency);

/// <param name="Listed">An active short-rent property: only these have nights to sell. The others are here for the stays they still have.</param>
/// <param name="Since">
/// The first night CasaZen can answer for: the day the property was added or its first stay, if earlier. The nights before it are not unsold nights, so
/// they are not available ones.
/// </param>
public sealed record ReportSuiteProperty(
    Guid Id,
    string Name,
    string Currency,
    bool Listed,
    DateTime CreatedAt,
    int? MinNights,
    string? City,
    string? Country,
    DateTime Since);

/// <summary>What every view of Report shares: the same days, the same properties and one currency.</summary>
/// <param name="Properties">The properties of the report, all in <paramref name="Currency"/>, by name.</param>
/// <param name="OtherCurrency">The properties asked for that the report leaves out because they are in another currency.</param>
/// <param name="Choices">Every listed property the caller reaches, whatever the filter.</param>
public sealed record ReportSuiteContext(
    HostScope Scope,
    ReportSuiteQuery Query,
    HostDashboardPeriod Period,
    HostDashboardPeriod? Comparison,
    DateTime Today,
    string Currency,
    IReadOnlyList<string> Currencies,
    IReadOnlyList<ReportSuiteProperty> Properties,
    IReadOnlyList<ReportSuiteProperty> OtherCurrency,
    IReadOnlyList<ReportSuiteProperty> Choices)
{
    public IReadOnlyList<Guid> PropertyIds { get; } = Properties.Select(p => p.Id).ToList();

    public IReadOnlyList<Guid> ListedIds { get; } = Properties.Where(p => p.Listed).Select(p => p.Id).ToList();
}

public sealed record ReportBucket(string Label, DateTime From, DateTime To, DateTime? ComparisonFrom, DateTime? ComparisonTo);

public static class ReportSuitePeriods
{
    /// <summary>
    /// The days a period is compared with. Whole calendar months are compared with whole calendar months, so that February has all of its nights in a leap
    /// year too, and the month before December is November and not thirty-one days.
    /// </summary>
    public static HostDashboardPeriod? ComparisonOf(DateOnly from, DateOnly to, ReportComparison compare)
    {
        switch (compare)
        {
            case ReportComparison.Year:
                return HostReportRules.PeriodOf(from.AddYears(-1), IsEndOfMonth(to) ? EndOfMonth(to.AddYears(-1)) : to.AddYears(-1));
            case ReportComparison.Previous when WholeMonths(from, to) is { } months:
                return HostReportRules.PeriodOf(from.AddMonths(-months), from.AddDays(-1));
            case ReportComparison.Previous:
                return HostReportRules.PeriodOf(from, to).Previous();
            default:
                return null;
        }
    }

    public static (HostOverviewSeriesUnit Unit, IReadOnlyList<ReportBucket> Buckets) BucketsOf(ReportSuiteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return BucketsOf(context.Query, context.Period, context.Comparison);
    }

    public static (HostOverviewSeriesUnit Unit, IReadOnlyList<ReportBucket> Buckets) BucketsOf(
        ReportSuiteQuery query, HostDashboardPeriod period, HostDashboardPeriod? comparison)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(period);

        var unit = HostReportRules.TrendUnitFor(period, HostTrendBucketUnit.Auto);
        int? months = unit != HostOverviewSeriesUnit.Month ? null
            : query.Compare == ReportComparison.Year ? 12
            : WholeMonths(query.From, query.To);

        DateTime Moved(DateTime edge)
        {
            if (edge == period.From)
                return comparison!.From;
            if (edge == period.To)
                return comparison!.To;
            var moved = months is { } back ? edge.AddMonths(-back) : comparison!.From + (edge - period.From);
            return moved > comparison!.To ? comparison.To : moved;
        }

        var buckets = HostOverviewSeriesRules.BucketsOf(period, unit)
            .Select(span => new ReportBucket(
                span.Label, span.From, span.To, comparison is null ? null : Moved(span.From), comparison is null ? null : Moved(span.To)))
            .ToList();
        return (unit, buckets);
    }

    private static int? WholeMonths(DateOnly from, DateOnly to) =>
        from.Day == 1 && IsEndOfMonth(to) ? (to.Year - from.Year) * 12 + to.Month - from.Month + 1 : null;

    private static bool IsEndOfMonth(DateOnly day) => day.AddDays(1).Day == 1;

    private static DateOnly EndOfMonth(DateOnly day) => new(day.Year, day.Month, DateTime.DaysInMonth(day.Year, day.Month));
}
