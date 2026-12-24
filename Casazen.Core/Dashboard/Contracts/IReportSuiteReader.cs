using Casazen.Core.Authorization;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Services;

namespace Casazen.Core.Dashboard.Contracts;

public interface IReportSuiteReader
{
    /// <exception cref="Exceptions.NotFoundException">A property asked for is not one the caller reaches.</exception>
    Task<ReportSuiteContext> OpenAsync(HostScope scope, ReportSuiteQuery query, CancellationToken cancellationToken = default);

    /// <summary>The confirmed stays with a night in <paramref name="period"/>.</summary>
    Task<IReadOnlyList<ReportStay>> StaysAsync(ReportSuiteContext context, HostDashboardPeriod period, CancellationToken cancellationToken = default);

    /// <summary>The nights of the listed properties in <paramref name="period"/>, one entry for each of them.</summary>
    Task<IReadOnlyList<ReportPropertyNights>> NightsAsync(ReportSuiteContext context, HostDashboardPeriod period, CancellationToken cancellationToken = default);
}

/// <param name="Amount">The commission of the whole stay; null when neither the channel nor the settings say it.</param>
/// <param name="Estimated">True when it is the percentage of the settings and not the one the channel reported.</param>
public sealed record ReportStayCommission(decimal? Amount, bool Estimated);

public interface IReportCommissionReader
{
    /// <summary>What the channels keep on the confirmed stays with a night in <paramref name="period"/>, by booking; zero for a stay of no channel.</summary>
    Task<IReadOnlyDictionary<Guid, ReportStayCommission>> CommissionsAsync(
        ReportSuiteContext context, HostDashboardPeriod period, CancellationToken cancellationToken = default);
}

/// <param name="Amount">Null when no mandate or settlement rule says what the agency keeps.</param>
public sealed record ReportAgencyShare(decimal? Amount, bool Estimated);

public interface IReportAgencyShareReader
{
    /// <summary>The management commissions that stay with the agency for the nights of <paramref name="period"/>.</summary>
    Task<ReportAgencyShare> AgencyShareAsync(ReportSuiteContext context, HostDashboardPeriod period, CancellationToken cancellationToken = default);
}

public interface IReportRatingsReader
{
    /// <summary>The average rating out of five of the reviews received in <paramref name="period"/>, by property; a property with none is missing.</summary>
    Task<IReadOnlyDictionary<Guid, decimal>> RatingsAsync(
        ReportSuiteContext context, HostDashboardPeriod period, CancellationToken cancellationToken = default);
}
