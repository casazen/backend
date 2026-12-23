using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Services;

namespace Casazen.Web.Dashboard.DTOs;

public sealed record ReportSuitePeriodDto(DateOnly From, DateOnly To)
{
    public static ReportSuitePeriodDto Of(HostDashboardPeriod period)
    {
        ArgumentNullException.ThrowIfNull(period);
        return new(DateOnly.FromDateTime(period.From), DateOnly.FromDateTime(period.To.AddDays(-1)));
    }
}

public sealed record ReportSuitePropertyDto(Guid Id, string Name, string Currency);

/// <summary>What the answer of every view opens with: the days, the currency and what the report leaves out.</summary>
public sealed record ReportSuiteFrameDto(
    ReportSuitePeriodDto Period,
    ReportSuitePeriodDto? Comparison,
    DateOnly Today,
    string Currency,
    IReadOnlyList<string> Currencies,
    IReadOnlyList<ReportSuitePropertyDto> Properties,
    IReadOnlyList<ReportSuitePropertyDto> OtherCurrency,
    IReadOnlyList<ReportSuitePropertyDto> Choices)
{
    public static ReportSuiteFrameDto Of(ReportSuiteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new(
            ReportSuitePeriodDto.Of(context.Period),
            context.Comparison is { } comparison ? ReportSuitePeriodDto.Of(comparison) : null,
            DateOnly.FromDateTime(context.Today),
            context.Currency,
            context.Currencies,
            Named(context.Properties),
            Named(context.OtherCurrency),
            Named(context.Choices));
    }

    private static List<ReportSuitePropertyDto> Named(IReadOnlyList<ReportSuiteProperty> properties) =>
        properties.Select(p => new ReportSuitePropertyDto(p.Id, p.Name, p.Currency)).ToList();
}
