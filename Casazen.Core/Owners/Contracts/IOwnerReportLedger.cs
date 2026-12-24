using Casazen.Core.Dashboard.Reports;

namespace Casazen.Core.Owners.Contracts;

public interface IOwnerReportLedger
{
    // What was posted for the owners whose month is published or closed, what the monthly statement would post for the others: those lines are a forecast.
    Task<ReportOwnerLedger> ReadAsync(
        Guid orgId, IReadOnlyCollection<Guid> propertyIds, ReportPeriod period, CancellationToken ct = default);
}
