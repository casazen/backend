using Casazen.Core.Services;

namespace Casazen.Core.Dashboard.Reports;

public sealed record ReportPeriod(DateOnly From, DateOnly To)
{
    public int Days => To.DayNumber - From.DayNumber + 1;

    public bool Contains(DateOnly day) => day >= From && day <= To;

    public static ReportPeriod Of(HostDashboardPeriod period)
    {
        ArgumentNullException.ThrowIfNull(period);
        return new ReportPeriod(DateOnly.FromDateTime(period.From), DateOnly.FromDateTime(period.To.AddDays(-1)));
    }
}

public static class ReportMath
{
    public static decimal Money(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);

    public static decimal? Ratio(decimal part, decimal whole) =>
        whole <= 0m ? null : Math.Round(part / whole, 4, MidpointRounding.AwayFromZero);

    public static decimal? Average(decimal sum, int count) => count <= 0 ? null : Money(sum / count);

    public static double? Median(IEnumerable<double> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var sorted = values.Order().ToArray();
        if (sorted.Length == 0)
            return null;

        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    public static IReadOnlyList<DateOnly> MonthsOf(ReportPeriod period)
    {
        ArgumentNullException.ThrowIfNull(period);

        var months = new List<DateOnly>();
        for (var month = new DateOnly(period.From.Year, period.From.Month, 1); month <= period.To; month = month.AddMonths(1))
            months.Add(month);

        return months;
    }

    public static bool SameCurrency(string? one, string? other) =>
        string.Equals(StayCurrency.Normalize(one), StayCurrency.Normalize(other), StringComparison.Ordinal);
}
