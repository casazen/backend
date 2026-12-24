using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.GuestPortal;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Bookings.Services;

public sealed class BookingChargeService(GuestHostExtraService extras, IGuestPortalLinkService links) : IBookingChargeService
{
    public async Task<BookingMoneyCharge> AddAsync(
        Guid orgId, Guid bookingId, BookingChargeInput input, string userId, CancellationToken ct = default) =>
        BookingMoneyCharges.Of(await extras.AddHostChargeAsync(orgId, bookingId, input, userId, ct));

    public Task RemoveAsync(Guid orgId, Guid bookingId, Guid chargeId, CancellationToken ct = default) =>
        extras.RemoveHostChargeAsync(orgId, bookingId, chargeId, ct);

    public async Task<BookingMoneyCharge> CollectAsync(
        Guid orgId, Guid bookingId, Guid chargeId, BookingChargeCollection collection, CancellationToken ct = default) =>
        BookingMoneyCharges.Of(await extras.CollectAsync(orgId, bookingId, chargeId, collection, ct));

    public async Task<BookingChargeLink> ShareLinkAsync(
        Guid orgId, Guid bookingId, Guid chargeId, bool send, string userId, CancellationToken ct = default)
    {
        var (url, sent) = await extras.ShareHostChargeAsync(orgId, bookingId, chargeId, send, userId, links, ct);
        return new BookingChargeLink(url, sent);
    }
}

internal static class BookingMoneyCharges
{
    // An extra the guest only put in the cart is not owed yet: it counts once the host added or approved it, or once it is paid.
    public static async Task<ILookup<Guid, BookingMoneyCharge>> OfAsync(
        AppDbContext db, Guid orgId, IReadOnlyCollection<Guid> bookingIds, CancellationToken ct)
    {
        var orders = bookingIds.Count == 0
            ? []
            : await db.GuestHostExtraOrders.AsNoTracking()
                .Where(o => o.OrgId == orgId && bookingIds.Contains(o.BookingId))
                .Where(o => o.Status == GuestHostExtraStatus.Paid || o.Status == GuestHostExtraStatus.Fulfilled
                    || o.Status == GuestHostExtraStatus.PendingBookingPayment
                    || ((o.Status == GuestHostExtraStatus.ReadyToPay || o.Status == GuestHostExtraStatus.CapturePending)
                        && (o.AddedByUserId != null || o.ApprovedAt != null)))
                .OrderBy(o => o.CreatedAt).ThenBy(o => o.Id)
                .ToListAsync(ct);
        return orders.ToLookup(o => o.BookingId, Of);
    }

    public static BookingMoneyCharge Of(GuestHostExtraOrder order)
    {
        var settled = order.Status is GuestHostExtraStatus.Paid or GuestHostExtraStatus.Fulfilled;
        return new BookingMoneyCharge(
            order.Id,
            order.Quantity > 1 ? $"{order.Name} × {order.Quantity}" : order.Name,
            order.Amount,
            order.IsPaidWithBooking,
            settled,
            order.IsHostCharge,
            settled ? order.PaidAt : null,
            !settled || order.IsPaidWithBooking ? null : order.CollectedWith switch
            {
                PaymentMethod.CashOnArrival => BookingChargeSettlement.Cash,
                PaymentMethod.BankTransfer => BookingChargeSettlement.BankTransfer,
                _ => BookingChargeSettlement.Card,
            },
            order.AgreedTime,
            order.AgreedCalendar)
        {
            CreditedOn = settled && order.ProviderAvailableOn is { } availableOn ? DateOnly.FromDateTime(availableOn) : null,
        };
    }
}
