using Casazen.Core.Authorization;
using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Dashboard.Reports;

public sealed class ReportChannelsService(
    AppDbContext db,
    IReportSuiteReader reader,
    IReportCommissionReader commissions,
    IHostDashboardService dashboard,
    IMarketplaceHealthService marketplace,
    TimeProvider timeProvider) : IReportChannelsService
{
    public async Task<ReportChannels> GetAsync(ReportSuiteContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var stays = await reader.StaysAsync(context, context.Period, cancellationToken);
        var staysBefore = context.Comparison is { } before ? await reader.StaysAsync(context, before, cancellationToken) : [];
        var (totals, rows) = await RowsAsync(context, context.Period, stays, cancellationToken);
        return new ReportChannels(
            totals,
            context.Comparison is { } days ? (await RowsAsync(context, days, staysBefore, cancellationToken)).Totals : null,
            rows,
            ReportChannelFigures.SharesOf(context, stays, staysBefore),
            await StatesAsync(context, cancellationToken));
    }

    private async Task<(ReportChannelTotals Totals, IReadOnlyList<ReportChannelRow> Rows)> RowsAsync(
        ReportSuiteContext context, HostDashboardPeriod period, IReadOnlyList<ReportStay> stays, CancellationToken cancellationToken)
    {
        var known = await commissions.CommissionsAsync(context, period, cancellationToken);
        var lost = await db.ReportBookings(context)
            .Where(ReportStayRules.IsLostStay())
            .Where(PropertyOccupancy.BookingTakesNightIn(period.From, period.To))
            .GroupBy(b => b.Source)
            .Select(g => new { Source = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        return ReportChannelRules.RowsOf(
            stays, known, lost.GroupBy(l => ReportStayRules.ChannelOf(l.Source)).ToDictionary(g => g.Key, g => g.Sum(l => l.Count)), period);
    }

    private async Task<IReadOnlyList<ReportChannelState>> StatesAsync(ReportSuiteContext context, CancellationToken cancellationToken)
    {
        var ids = context.ListedIds.ToHashSet();
        var late = timeProvider.GetUtcNow().UtcDateTime.AddMinutes(-PropertyICalSchedule.StaleAfterMinutes);
        var feeds = (await dashboard.GetIcalFeedsAsync(context.Scope, cancellationToken))
            .Where(feed => !feed.Deprecated && ids.Contains(feed.PropertyId))
            .Select(feed => (
                Name: feed.Channel switch
                {
                    ICalFeedChannel.Airbnb => "Airbnb",
                    ICalFeedChannel.BookingCom => "Booking.com",
                    _ => string.IsNullOrWhiteSpace(feed.Label) ? "iCal" : feed.Label.Trim(),
                },
                Link: ReportChannelLink.Calendar,
                Status: feed.LastImportStatus == PropertyICalImportStatus.Failure ? ReportChannelStatus.Failed
                    : feed.LastImportAt is not { } at ? ReportChannelStatus.Waiting
                    : at < late ? ReportChannelStatus.Late
                    : ReportChannelStatus.Active,
                UpdatedAt: feed.LastImportAt,
                feed.PropertyId));

        var connected = (await marketplace.GetHealthAsync(context.Scope.OrgId, context.Scope, null, ct: cancellationToken)).Items
            .Where(item => item.Kind == MarketplaceActivationKind.Channel && item.Status != MarketplaceActivationStatus.Deactivated
                && item.PropertyId is { } id && ids.Contains(id))
            .Select(item => (
                item.Name,
                Link: ReportChannelLink.Manager,
                Status: item.Status == MarketplaceActivationStatus.ToFix || item.Error is not null ? ReportChannelStatus.Failed
                    : item.Status == MarketplaceActivationStatus.Active ? ReportChannelStatus.Active
                    : ReportChannelStatus.Waiting,
                UpdatedAt: item.LastSyncedAt,
                PropertyId: item.PropertyId!.Value));

        var onSite = await db.Properties.AsNoTracking().InScope(context.Scope)
            .Where(p => context.ListedIds.Contains(p.Id))
            .Where(PublicListing.IsPublished)
            .CountAsync(cancellationToken);
        var site = onSite > 0 ? new[] { new ReportChannelState(string.Empty, ReportChannelLink.Site, ReportChannelStatus.Active, null, onSite, 0) } : [];

        return feeds.Concat(connected)
            .GroupBy(row => (Name: row.Name.ToUpperInvariant(), row.Link))
            .Select(group => new ReportChannelState(
                group.First().Name,
                group.Key.Link,
                group.Select(row => row.Status).OrderBy(Severity).First(),
                group.Min(row => row.UpdatedAt),
                group.Select(row => row.PropertyId).Distinct().Count(),
                group.Where(row => row.Status is ReportChannelStatus.Failed or ReportChannelStatus.Late).Select(row => row.PropertyId).Distinct().Count()))
            .OrderBy(state => Severity(state.Status))
            .ThenBy(state => state.Name, StringComparer.OrdinalIgnoreCase)
            .Concat(site)
            .ToList();
    }

    private static int Severity(ReportChannelStatus status) => status switch
    {
        ReportChannelStatus.Failed => 0,
        ReportChannelStatus.Late => 1,
        ReportChannelStatus.Waiting => 2,
        _ => 3,
    };
}
