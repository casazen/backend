using System.Linq.Expressions;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Dashboard.Reports;

internal static class ReportSuiteQueries
{
    /// <summary>The bookings of the properties of the report, whatever their state. The context was narrowed to the caller's reach when it was opened.</summary>
    public static IQueryable<Booking> ReportBookings(this AppDbContext db, ReportSuiteContext context)
    {
        var orgId = context.Scope.OrgId;
        var ids = context.PropertyIds;
        return db.Bookings.AsNoTracking().Where(b => b.OrgId == orgId && ids.Contains(b.PropertyId));
    }

    public static IQueryable<Booking> ConfirmedIn(this IQueryable<Booking> bookings, HostDashboardPeriod period) =>
        bookings.Where(StayKpiRules.IsConfirmedStay()).Where(PropertyOccupancy.BookingTakesNightIn(period.From, period.To));

    public static async Task<IReadOnlyList<ReportStay>> ToReportStaysAsync(this IQueryable<Booking> bookings, CancellationToken cancellationToken)
    {
        var rows = await bookings.Select(Projection).ToListAsync(cancellationToken);
        return rows.Select(row =>
        {
            var price = OwnerLedgerRules.GrossOfStay(FiscalCopy.IsOtaBookingSource(row.Source), row.BasePrice, row.TotalPrice, row.TouristTax);
            return new ReportStay(
                row.Id, row.PropertyId, row.Source, price, price > 0m || row.PriceOverridden, row.CheckIn, row.CheckOut, row.CreatedAt, row.CancelledAt);
        }).ToList();
    }

    private static readonly Expression<Func<Booking, Row>> Projection = b => new Row(
        b.Id, b.PropertyId, b.Source, b.BasePrice, b.TotalPrice, b.TouristTax, b.PriceOverridden, b.CheckInDate, b.CheckOutDate, b.CreatedAt, b.CancelledAt);

    private sealed record Row(
        Guid Id,
        Guid PropertyId,
        BookingSource Source,
        decimal BasePrice,
        decimal TotalPrice,
        decimal TouristTax,
        bool PriceOverridden,
        DateTime CheckIn,
        DateTime CheckOut,
        DateTime CreatedAt,
        DateTime? CancelledAt);
}
