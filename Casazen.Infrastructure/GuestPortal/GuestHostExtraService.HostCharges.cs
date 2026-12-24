using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.GuestPortal;

public sealed partial class GuestHostExtraService
{
    public async Task<GuestHostExtraOrder> AddHostChargeAsync(
        Guid orgId, Guid bookingId, BookingChargeInput input, string userId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var name = input.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > BookingChargeRules.NameMaxLength)
            throw new DomainRuleException("booking_charge_name_invalid", "BookingChargeNameInvalid");
        if (input.Amount is <= 0m or > BookingChargeRules.MaxAmount || decimal.Round(input.Amount, 2) != input.Amount)
            throw new DomainRuleException("booking_charge_amount_invalid", "BookingChargeAmountInvalid");

        var booking = await StayAsync(orgId, bookingId, ct);
        if (booking.NoShowAt is not null || booking.Status is not (BookingStatus.Confirmed or BookingStatus.CheckedIn or BookingStatus.CheckedOut))
            throw new DomainRuleException("booking_charge_not_allowed", "BookingChargeNotAllowed");

        var id = Guid.NewGuid();
        var order = new GuestHostExtraOrder
        {
            Id = id,
            OrgId = orgId,
            BookingId = bookingId,
            // No catalogue entry behind it: its own id keeps it under a lock of its own.
            ExtraId = id,
            Name = name,
            Quantity = 1,
            Amount = input.Amount,
            Currency = StayCurrency.ForProperty(booking.Property),
            Status = GuestHostExtraStatus.ReadyToPay,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
            AddedByUserId = userId,
        };
        db.GuestHostExtraOrders.Add(order);
        await db.SaveChangesAsync(ct);
        return order;
    }

    public async Task RemoveHostChargeAsync(Guid orgId, Guid bookingId, Guid orderId, CancellationToken ct)
    {
        await HostChargeAsync(orgId, bookingId, orderId, ct);
        await ChangeStatusAsync(orgId, bookingId, orderId, GuestHostExtraStatus.Cancelled, isHost: true, ct);
    }

    public async Task<GuestHostExtraOrder> CollectAsync(
        Guid orgId, Guid bookingId, Guid orderId, BookingChargeCollection collection, CancellationToken ct)
    {
        if (collection.Method is not (PaymentMethod.CashOnArrival or PaymentMethod.BankTransfer))
            throw new DomainRuleException("payment_method_not_allowed", "PaymentMethodNotAllowed");
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(RomeCalendar.TodayAt(now));
        var receivedOn = collection.ReceivedOn ?? today;
        if (receivedOn > today)
            throw new DomainRuleException("payment_received_on_future", "PaymentReceivedOnFuture");

        var orders = db.GuestHostExtraOrders.Where(x => x.OrgId == orgId && x.BookingId == bookingId);
        var key = await orders.Where(x => x.Id == orderId).Select(x => (Guid?)x.ExtraId).SingleOrDefaultAsync(ct) ?? throw ChargeNotFound();
        await using var tx = await LockAsync(key, ct);
        var order = await orders.SingleAsync(x => x.Id == orderId, ct);
        if (order.CollectedWith == collection.Method)
            return order;
        if (order.Status != GuestHostExtraStatus.ReadyToPay)
            throw Unavailable();

        // The guest may have the payment page open: it is closed first, so the same charge is never paid twice.
        if (order.StripeIntentId is { } intentId)
        {
            var intent = await stripe.GetPaymentIntentAsync(intentId, order.StripeAccountId, ct);
            if (!IsOpen(intent) && intent.Status != "canceled")
            {
                if (order.StripeAccountId is { } account)
                    await ApplyObservationAsync(order, intent, account, ct);
                if (tx is not null) await tx.CommitAsync(ct);
                await FlushEmailsAsync(ct);
                throw new DomainConflictException("payment_in_progress", "PaymentInProgress");
            }
            await ReleaseIntentAsync(orgId, intent, order.StripeAccountId, ct);
        }

        order.CollectedWith = collection.Method;
        order.PaidAt = receivedOn == today ? now.UtcDateTime : DateTime.SpecifyKind(receivedOn.ToDateTime(new TimeOnly(12, 0)), DateTimeKind.Utc);
        await GuestExtraFiscalPayment.SavePaidAsync(db, order, ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return order;
    }

    public async Task<(string Url, bool Sent)> ShareHostChargeAsync(
        Guid orgId, Guid bookingId, Guid orderId, bool send, string userId, IGuestPortalLinkService links, CancellationToken ct)
    {
        var order = await HostChargeAsync(orgId, bookingId, orderId, ct);
        var booking = await StayAsync(orgId, bookingId, ct);
        if (order.Status != GuestHostExtraStatus.ReadyToPay || !CanSell(booking) || flags?.IsEnabled(FeatureFlags.GuestPortal) != true)
            throw new DomainRuleException("booking_charge_link_unavailable", "BookingChargeLinkUnavailable");
        var made = await links.GetOrCreateAsync(orgId, bookingId, userId, ct)
            ?? throw new DomainRuleException("booking_charge_link_unavailable", "BookingChargeLinkUnavailable");
        var sent = send && emails is not null && await emails.SendAsync(order, GuestHostExtraEmail.Charge, ct);
        return ($"{links.BuildUrl(made.Link)}?page=extras", sent);
    }

    private async Task<bool> IsStillPayableAsync(PortalContext portal, GuestHostExtraOrder order, Booking booking, CancellationToken ct)
    {
        if (order.IsHostCharge)
            return true;
        var extra = await db.GuestHostExtras.SingleOrDefaultAsync(x => x.OrgId == portal.OrgId &&
            x.Id == order.ExtraId && x.PropertyIds.Contains(portal.PropertyId), ct);
        return extra is not null && await IsAvailableAsync(extra, booking, order.Quantity, order.Id, ct, approved: order.ApprovedAt is not null);
    }

    private async Task<Booking> StayAsync(Guid orgId, Guid bookingId, CancellationToken ct) =>
        await db.Bookings.AsNoTracking().Include(x => x.Property).Include(x => x.Org)
            .SingleOrDefaultAsync(x => x.OrgId == orgId && x.Id == bookingId, ct)
        ?? throw new NotFoundException("Booking not found") { Code = "booking_not_found", MessageKey = "BookingNotFound" };

    private async Task<GuestHostExtraOrder> HostChargeAsync(Guid orgId, Guid bookingId, Guid orderId, CancellationToken ct) =>
        await db.GuestHostExtraOrders.AsNoTracking()
            .SingleOrDefaultAsync(x => x.OrgId == orgId && x.BookingId == bookingId && x.Id == orderId && x.AddedByUserId != null, ct)
        ?? throw ChargeNotFound();

    private static NotFoundException ChargeNotFound() =>
        new("Booking charge not found") { Code = "booking_charge_not_found", MessageKey = "BookingChargeNotFound" };
}
