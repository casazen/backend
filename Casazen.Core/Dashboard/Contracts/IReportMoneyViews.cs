using Casazen.Core.Dashboard.Reports;

namespace Casazen.Core.Dashboard.Contracts;

public interface IReportMarginsService
{
    Task<ReportMarginsView> GetAsync(ReportSuiteContext context, bool ownersHidden, CancellationToken ct = default);
}

public interface IReportCollectionsService
{
    Task<ReportCollectionsView> GetAsync(ReportSuiteContext context, CancellationToken ct = default);
}

public interface IReportGuestsService
{
    Task<ReportGuestsView> GetAsync(ReportSuiteContext context, bool amountsHidden, CancellationToken ct = default);
}

public interface IReportOperationsService
{
    Task<ReportOperationsView> GetAsync(ReportSuiteContext context, bool amountsHidden, CancellationToken ct = default);
}

public interface IReportOwnersService
{
    Task<ReportOwnersView> GetAsync(ReportSuiteContext context, CancellationToken ct = default);
}

public interface IReportFilesService
{
    Task<ReportFilesView> GetAsync(ReportSuiteContext context, CancellationToken ct = default);
}
