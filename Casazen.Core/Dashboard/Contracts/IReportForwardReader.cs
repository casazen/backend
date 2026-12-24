using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Services;

namespace Casazen.Core.Dashboard.Contracts;

/// <summary>What Report says of the days to come, whatever the period chosen.</summary>
public interface IReportForwardReader
{
    /// <summary>What is booked for each of <paramref name="windows"/>, and what was for the same days a year ago on the same day of that year.</summary>
    Task<IReadOnlyList<ReportBooked>> BookedAsync(
        ReportSuiteContext context, IReadOnlyList<HostDashboardPeriod> windows, CancellationToken cancellationToken = default);

    /// <summary>The nights of next month, one by one.</summary>
    Task<ReportNightsMonth> NextMonthAsync(ReportSuiteContext context, CancellationToken cancellationToken = default);
}
