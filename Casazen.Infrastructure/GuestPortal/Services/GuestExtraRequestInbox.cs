using System.Globalization;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.GuestPortal.Services;

public enum GuestExtraRequestTab { Todo, Pay, Done, Closed }

public sealed record GuestExtraRequestCounts(int Todo, int Pay, int Done, int Closed);

public sealed record GuestExtraRequestView(
    Guid Id, Guid BookingId, string BookingCode, Guid PropertyId, string PropertyName,
    string GuestName, string GuestFirstName, string CheckIn, string CheckOut, int Guests,
    string Name, string? Calendar, int Quantity, decimal UnitAmount, decimal Amount, string Currency,
    string Status, string Tab, string? ClosedReason, DateTime CreatedAt, DateTime? ServiceStartsAt, string? StandardTime,
    DateTime? ApprovedAt, DateTime? PaymentDueAt, int PaymentRemindersSent, string? AgreedTime, bool NeedsTime,
    string? GuestNote, string? DeclineReason, string? DeclineMessage, bool CanWithdraw, DateTime? PaidAt, DateTime? ClosedAt, string? PropertyCity, DateTime? HostRemindedAt);

public sealed class GuestExtraRequestInbox(AppDbContext db, IFeatureFlags flags, GuestHostExtraService extras)
{
    public const int MaxItems = 100;

    private sealed record Row(GuestHostExtraOrder Order, string BookingCode, Guid PropertyId, string PropertyName,
        string FirstName, string LastName, DateTime CheckIn, DateTime CheckOut, int Guests, TimeOnly? CheckInFrom, TimeOnly? CheckOutBy, string City);

    public async Task<(IReadOnlyList<GuestExtraRequestView> Items, GuestExtraRequestCounts Counts)> ListAsync(
        HostScope scope, GuestExtraRequestTab tab, Guid? bookingId, CancellationToken ct)
    {
        var orders = InScope(scope);
        var counts = await CountsAsync(orders, ct);
        var filtered = Tab(orders, tab);
        if (bookingId is { } booking)
            filtered = filtered.Where(x => x.BookingId == booking);
        filtered = tab == GuestExtraRequestTab.Todo
            ? filtered.OrderBy(x => x.ServiceStartsAt ?? x.CreatedAt).ThenBy(x => x.CreatedAt)
            : filtered.OrderByDescending(x => x.ClosedAt ?? x.PaidAt ?? x.ApprovedAt ?? x.CreatedAt);
        var rows = await Project(filtered.Take(MaxItems)).ToListAsync(ct);
        return (rows.Select(View).ToList(), counts);
    }

    public Task<int> PendingAsync(HostScope scope, CancellationToken ct) =>
        Tab(InScope(scope), GuestExtraRequestTab.Todo).CountAsync(ct);

    public async Task<GuestExtraRequestView?> GetAsync(HostScope scope, Guid id, CancellationToken ct)
    {
        var row = await Project(Visible(InScope(scope)).Where(x => x.Id == id)).SingleOrDefaultAsync(ct);
        return row is null ? null : View(row);
    }

    public Task<Guid?> BookingOfAsync(HostScope scope, Guid id, CancellationToken ct) =>
        Visible(InScope(scope)).Where(x => x.Id == id).Select(x => (Guid?)x.BookingId).SingleOrDefaultAsync(ct);

    private IQueryable<GuestHostExtraOrder> InScope(HostScope scope)
    {
        // A request chosen at checkout waits for the booking: the host decides on it once the stay is confirmed.
        var bookings = db.Bookings.Where(b => b.OrgId == scope.OrgId && b.Status != BookingStatus.Pending).InScope(scope).Select(b => b.Id);
        return db.GuestHostExtraOrders.Where(x => x.OrgId == scope.OrgId && x.NeedsApproval && bookings.Contains(x.BookingId));
    }

    // A request whose card authorisation is not done yet is not a request the host can decide on.
    private static IQueryable<GuestHostExtraOrder> Visible(IQueryable<GuestHostExtraOrder> orders) =>
        orders.Where(x => x.Status != GuestHostExtraStatus.AwaitingAuthorization && x.Status != GuestHostExtraStatus.PendingBookingPayment);

    private static IQueryable<GuestHostExtraOrder> Tab(IQueryable<GuestHostExtraOrder> orders, GuestExtraRequestTab tab) => tab switch
    {
        GuestExtraRequestTab.Todo => orders.Where(x => x.Status == GuestHostExtraStatus.Requested),
        GuestExtraRequestTab.Pay => orders.Where(x => (x.Status == GuestHostExtraStatus.ReadyToPay || x.Status == GuestHostExtraStatus.CapturePending) &&
            x.ApprovedAt != null),
        GuestExtraRequestTab.Done => orders.Where(x => x.Status == GuestHostExtraStatus.Paid || x.Status == GuestHostExtraStatus.Fulfilled),
        _ => orders.Where(x => x.Status == GuestHostExtraStatus.Declined || x.Status == GuestHostExtraStatus.Cancelled),
    };

    private static async Task<GuestExtraRequestCounts> CountsAsync(IQueryable<GuestHostExtraOrder> orders, CancellationToken ct)
    {
        var byStatus = await orders.GroupBy(x => new { x.Status, Approved = x.ApprovedAt != null })
            .Select(g => new { g.Key.Status, g.Key.Approved, Count = g.Count() }).ToListAsync(ct);
        int Sum(Func<GuestHostExtraStatus, bool, bool> match) => byStatus.Where(x => match(x.Status, x.Approved)).Sum(x => x.Count);
        return new(
            Sum((s, _) => s == GuestHostExtraStatus.Requested),
            Sum((s, approved) => approved && s is GuestHostExtraStatus.ReadyToPay or GuestHostExtraStatus.CapturePending),
            Sum((s, _) => s is GuestHostExtraStatus.Paid or GuestHostExtraStatus.Fulfilled),
            Sum((s, _) => s is GuestHostExtraStatus.Declined or GuestHostExtraStatus.Cancelled));
    }

    private IQueryable<Row> Project(IQueryable<GuestHostExtraOrder> orders) =>
        from order in orders
        join booking in db.Bookings on order.BookingId equals booking.Id
        select new Row(order, booking.BookingCode, booking.PropertyId, booking.Property.Name, booking.Guest.FirstName,
            booking.Guest.LastName, booking.CheckInDate, booking.CheckOutDate, booking.NumberOfGuests,
            booking.Property.CheckInFrom, booking.Property.CheckOutBy, booking.Property.City);

    private GuestExtraRequestView View(Row row)
    {
        var order = row.Order;
        var agreedTimes = flags.IsEnabled(FeatureFlags.BookingFlowAgreedTimes);
        var calendar = order.AgreedCalendar;
        var standard = calendar switch
        {
            GuestHostExtraCalendar.EarlyCheckIn => row.CheckInFrom ?? BookingFlowRules.FallbackCheckInTime,
            GuestHostExtraCalendar.LateCheckOut => row.CheckOutBy ?? BookingFlowRules.FallbackCheckOutTime,
            _ => (TimeOnly?)null,
        };
        var tab = order.Status switch
        {
            GuestHostExtraStatus.Requested => GuestExtraRequestTab.Todo,
            GuestHostExtraStatus.ReadyToPay or GuestHostExtraStatus.CapturePending => GuestExtraRequestTab.Pay,
            GuestHostExtraStatus.Paid or GuestHostExtraStatus.Fulfilled => GuestExtraRequestTab.Done,
            _ => GuestExtraRequestTab.Closed,
        };
        var closedReason = tab != GuestExtraRequestTab.Closed ? (GuestExtraClosedReason?)null
            : order.ClosedReason ?? (order.Status == GuestHostExtraStatus.Declined ? GuestExtraClosedReason.Declined : GuestExtraClosedReason.GuestCancelled);
        return new GuestExtraRequestView(
            order.Id, order.BookingId, BookingCodes.Format(row.BookingCode), row.PropertyId, row.PropertyName,
            $"{row.FirstName} {row.LastName}".Trim(), row.FirstName,
            Day(row.CheckIn), Day(row.CheckOut), row.Guests,
            order.Name, calendar?.ToString(), order.Quantity,
            order.Quantity > 0 ? decimal.Round(order.Amount / order.Quantity, 2) : order.Amount, order.Amount, order.Currency,
            order.Status.ToString(), tab.ToString().ToLowerInvariant(), closedReason?.ToString(),
            order.CreatedAt, order.ServiceStartsAt, Time(standard),
            order.ApprovedAt, order.PaymentDueAt, order.PaymentRemindersSent, Time(order.AgreedTime),
            agreedTimes && calendar is not null && order.Status == GuestHostExtraStatus.Requested,
            order.GuestNote, order.DeclineReason?.ToString(), order.DeclineMessage, extras.CanWithdraw(order), order.PaidAt, order.ClosedAt,
            string.IsNullOrWhiteSpace(row.City) ? null : row.City.Trim(), order.HostRemindedAt);
    }

    private static string Day(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string? Time(TimeOnly? value) => value?.ToString("HH:mm", CultureInfo.InvariantCulture);
}
