using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Services;

/// <summary>
/// Platform statistics for the admin dashboard. The CIN figures (<c>CinValid</c>, <c>CinMissing</c>, <c>CinInvalid</c>,
/// <c>CinTotal</c>) are about the short-rent properties only (PM-01: the CIN is an obligation of the short stays), so
/// <c>CinTotal</c> is not greater than <c>TotalProperties</c>.
/// </summary>
public record AdminStats(
    int TotalProperties,
    int ActiveProperties,
    int TotalBookings,
    int BookingsThisMonth,
    int UpcomingCheckIns,
    decimal TotalRevenue,
    int CinValid,
    int CinMissing,
    int CinInvalid,
    int CinTotal,
    int OtaSynced,
    int OtaFailed,
    int OtaNeverSynced);

public record CinComplianceItem(
    Guid PropertyId,
    string PropertyName,
    string OwnerId,
    string OwnerEmail,
    string? CinCode,
    string CinStatus,
    string City,
    string? OwnerName = null,
    Guid? OrgId = null,
    string? OrgName = null);

public record OtaSyncItem(Guid Id, string PropertyName, string Platform, DateTime? LastSyncAt);

public record JobStatus(
    string JobName,
    string CronExpression,
    DateTime? LastRun,
    string LastStatus,
    DateTime? NextRun);

public sealed record AdminOverview(
    int TotalUsers,
    int ActiveUsers,
    int TotalWorkspaces,
    int ActiveWorkspaces,
    int ActiveSubscriptions,
    int TrialingSubscriptions,
    int PastDueSubscriptions,
    int UnpaidSubscriptions,
    int TotalInvoices,
    int TaxReview,
    int SdiManualRequired,
    int SdiFailed,
    int SdiPending,
    int SdiSubmitted,
    int SdiManualIssued,
    int SdiQueued,
    int SdiReady,
    int SdiReview,
    int SdiRejected,
    int SdiDelivered,
    int MonthInvoices,
    decimal MonthGrossEur);

public sealed record AdminWorkspace(Org Org, int ActiveMembers, int InvoiceCount);

public interface IAdminService
{
    Task<AdminOverview> GetOverviewAsync(CancellationToken cancellationToken);

    Task<(IReadOnlyList<AdminWorkspace> Items, int TotalCount)> GetWorkspacesAsync(
        string? search, SubscriptionStatus? subscriptionStatus, PlanTier? planTier,
        int page, int pageSize, CancellationToken cancellationToken, bool? longRentInternal = null);

    Task<AdminStats> GetStatsAsync();

    Task<(IEnumerable<CinComplianceItem> Items, int TotalCount)> GetCinComplianceAsync(
        string? cinStatus, int page, int pageSize);

    Task<(IEnumerable<OtaSyncItem> Items, int TotalCount)> GetOtaSyncAsync(
        string status, int page, int pageSize, CancellationToken cancellationToken);

    Task<IEnumerable<JobStatus>> GetJobStatusesAsync();
}
