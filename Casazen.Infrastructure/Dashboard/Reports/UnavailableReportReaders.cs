using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Dashboard.Reports;

public sealed class UnavailableAgencyShareReader : IReportAgencyShareReader
{
    public Task<ReportAgencyShare> AgencyShareAsync(
        ReportSuiteContext context, HostDashboardPeriod period, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ReportAgencyShare(null, false));
}

public sealed class UnavailableRatingsReader : IReportRatingsReader
{
    public Task<IReadOnlyDictionary<Guid, decimal>> RatingsAsync(
        ReportSuiteContext context, HostDashboardPeriod period, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, decimal>>(new Dictionary<Guid, decimal>());
}
