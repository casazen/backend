using Casazen.Core.Dashboard.Reports;

namespace Casazen.Core.Dashboard.Contracts;

public interface IReportOverviewService
{
    Task<ReportOverview> GetAsync(ReportSuiteContext context, bool ownersHidden, CancellationToken cancellationToken = default);
}

public interface IReportRevenueService
{
    Task<ReportRevenue> GetAsync(ReportSuiteContext context, CancellationToken cancellationToken = default);
}

public interface IReportOccupancyService
{
    Task<ReportOccupancy> GetAsync(ReportSuiteContext context, CancellationToken cancellationToken = default);
}

public interface IReportChannelsService
{
    Task<ReportChannels> GetAsync(ReportSuiteContext context, CancellationToken cancellationToken = default);
}
