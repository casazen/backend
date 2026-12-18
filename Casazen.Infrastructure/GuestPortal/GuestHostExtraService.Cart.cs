using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Stripe;

namespace Casazen.Infrastructure.GuestPortal;

public sealed partial class GuestHostExtraService
{
    // Stripe metadata values stop at 500 characters: ten order ids, comma separated, stay below it.
    public const int CartLimit = 10;
    private const string CartOrdersKey = "order_ids";

    private bool CartEnabled => flags?.IsEnabled(FeatureFlags.GuestExtrasCart) == true;

    private static bool IsInCart(GuestHostExtraOrder order) => order.Status == GuestHostExtraStatus.ReadyToPay;

    private static bool IsOpen(PaymentIntent intent) =>
        intent.Status is "requires_payment_method" or "requires_confirmation" or "requires_action";

    public async Task<GuestHostExtraPayment> PayCartAsync(PortalContext portal, IReadOnlyCollection<Guid> orderIds, CancellationToken ct)
    {
        var ids = orderIds.Distinct().ToList();
        if (ids.Count is 0 or > CartLimit) throw Unavailable();
        var booking = await BookingAsync(portal, ct);
        var publicKey = configuration["Stripe:PublishableKey"];
        if (!CanSell(booking) || !await AllowsSalesAsync(portal, ct) || string.IsNullOrWhiteSpace(publicKey) ||
            booking!.Org.StripeConnectedAccountId is not { Length: > 0 } account)
            throw Unavailable();
        var extraIds = await Orders(portal).Where(x => ids.Contains(x.Id)).Select(x => x.ExtraId).ToListAsync(ct);
        if (extraIds.Count != ids.Count) throw Unavailable();

        await using var tx = await LockAllAsync(extraIds, ct);
        var orders = await Orders(portal).Where(x => ids.Contains(x.Id)).OrderBy(x => x.CreatedAt).ToListAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        if (orders.Any(x => x.Status != GuestHostExtraStatus.ReadyToPay || x.PaymentDueAt <= now) ||
            orders.Select(x => x.Currency).Distinct().Count() != 1)
            throw Unavailable();

        var started = orders.Select(x => x.StripeIntentId).Distinct().ToList();
        if (started is [{ } sharedId] && orders.All(x => x.StripeAccountId == account) &&
            await db.GuestHostExtraOrders.CountAsync(x => x.OrgId == portal.OrgId && x.StripeIntentId == sharedId, ct) == orders.Count)
        {
            var current = await stripe.GetPaymentIntentAsync(sharedId, account, ct);
            if (IsOpen(current))
            {
                if (tx is not null) await tx.CommitAsync(ct);
                return new(current.ClientSecret, publicKey, account);
            }
        }

        var released = new List<string>();
        foreach (var group in orders.Where(x => x.StripeIntentId is not null).GroupBy(x => (x.StripeIntentId!, x.StripeAccountId)))
        {
            var previous = await stripe.GetPaymentIntentAsync(group.Key.Item1, group.Key.StripeAccountId, ct);
            // Money already moving on an earlier payment wins: the cart is offered again without what it settles.
            if (!IsOpen(previous) && previous.Status != "canceled")
            {
                foreach (var order in group)
                    await ApplyObservationAsync(order, previous, group.Key.StripeAccountId ?? account, ct);
                if (tx is not null) await tx.CommitAsync(ct);
                await FlushEmailsAsync(ct);
                throw Unavailable();
            }
            await ReleaseIntentAsync(portal.OrgId, previous, group.Key.StripeAccountId, ct);
            released.Add(previous.Id);
        }

        foreach (var order in orders)
        {
            var extra = await db.GuestHostExtras.SingleOrDefaultAsync(x => x.OrgId == portal.OrgId &&
                x.Id == order.ExtraId && x.PropertyIds.Contains(portal.PropertyId), ct);
            if (extra is null || !await IsAvailableAsync(extra, booking, order.Quantity, order.Id, ct, approved: order.ApprovedAt is not null))
                throw Unavailable();
        }

        var total = orders.Sum(x => x.Amount);
        if (total > 999_999.99m) throw Unavailable();
        var metadata = new Dictionary<string, string>
        {
            ["kind"] = "guest-host-extra",
            [CartOrdersKey] = string.Join(',', orders.Select(x => x.Id.ToString("D"))),
            ["org_id"] = portal.OrgId.ToString("D"),
        };
        var intent = await stripe.CreateConnectedAccountPaymentIntentAsync(account, Minor(total), StayCurrency.ForStripe(orders[0].Currency),
            metadata, CartKey(orders, released), string.Join(", ", orders.Select(x => x.Name)), ct);
        foreach (var order in orders)
        {
            order.StripeIntentId = intent.Id;
            order.StripeAccountId = account;
        }
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        await FlushEmailsAsync(ct);
        return new(intent.ClientSecret, publicKey, account);
    }

    public async Task<GuestHostExtraOrderView> ChangeQuantityAsync(PortalContext portal, Guid orderId, int quantity, CancellationToken ct)
    {
        var booking = await BookingAsync(portal, ct);
        if (!CanSell(booking) || !await AllowsSalesAsync(portal, ct) || quantity is < 1 or > 100)
            throw Unavailable();
        var key = await Orders(portal).Where(x => x.Id == orderId).Select(x => (Guid?)x.ExtraId).SingleOrDefaultAsync(ct);
        if (key is null) throw Unavailable();

        await using var tx = await LockAsync(key.Value, ct);
        var order = await Orders(portal).SingleAsync(x => x.Id == orderId, ct);
        var extra = await db.GuestHostExtras.SingleOrDefaultAsync(x => x.OrgId == portal.OrgId &&
            x.Id == order.ExtraId && x.PropertyIds.Contains(portal.PropertyId), ct);
        // An approved extra keeps what the host approved: only an instant one changes in the cart.
        if (extra is not { Pricing: GuestHostExtraPricing.PerUnit } || order.Status != GuestHostExtraStatus.ReadyToPay ||
            order.NeedsApproval || order.ApprovedAt is not null)
            throw Unavailable();
        if (order.Quantity == quantity) return View(order);
        if (!await IsAvailableAsync(extra, booking!, quantity, order.Id, ct))
            throw Unavailable();

        if (order.StripeIntentId is { } intentId)
        {
            var intent = await stripe.GetPaymentIntentAsync(intentId, order.StripeAccountId, ct);
            if (!IsOpen(intent) && intent.Status != "canceled")
            {
                if (order.StripeAccountId is { } account)
                    await ApplyObservationAsync(order, intent, account, ct);
                if (tx is not null) await tx.CommitAsync(ct);
                await FlushEmailsAsync(ct);
                throw Unavailable();
            }
            await ReleaseIntentAsync(portal.OrgId, intent, order.StripeAccountId, ct);
        }
        order.Quantity = quantity;
        order.Amount = Price(extra, booking!, quantity);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return View(order);
    }

    private async Task ObserveCartAsync(PaymentIntent intent, string account, Guid orgId, string cart, CancellationToken ct)
    {
        var ids = cart.Split(',').Select(x => Guid.TryParse(x, out var id) ? id : Guid.Empty).Where(x => x != Guid.Empty).Take(CartLimit).ToList();
        var orders = db.GuestHostExtraOrders.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.OrgId == orgId && ids.Contains(x.Id));
        var extraIds = await orders.Select(x => x.ExtraId).ToListAsync(ct);
        if (extraIds.Count == 0) return;
        await using var tx = await LockAllAsync(extraIds, ct);
        foreach (var order in await orders.ToListAsync(ct))
            await ApplyObservationAsync(order, intent, account, ct);
        if (tx is not null) await tx.CommitAsync(ct);
        await FlushEmailsAsync(ct);
    }

    private async Task<List<Guid>> CartOfAsync(PortalContext portal, Guid orderId, CancellationToken ct)
    {
        var intentId = await Orders(portal).Where(x => x.Id == orderId).Select(x => x.StripeIntentId).SingleOrDefaultAsync(ct);
        if (intentId is null) return [];
        return await Orders(portal).Where(x => x.StripeIntentId == intentId).Select(x => x.Id).Take(CartLimit + 1).ToListAsync(ct);
    }

    private async Task<decimal> IntentTotalAsync(GuestHostExtraOrder order, CancellationToken ct)
    {
        var others = await db.GuestHostExtraOrders.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.OrgId == order.OrgId && x.Id != order.Id && x.StripeIntentId == order.StripeIntentId)
            .SumAsync(x => x.Amount, ct);
        return order.Amount + others;
    }

    // The other orders of a shared payment leave it before it is cancelled, or Stripe's cancellation would close them too.
    private async Task DetachSiblingsAsync(GuestHostExtraOrder order, CancellationToken ct)
    {
        if (order.StripeIntentId is not { } intentId) return;
        var siblings = await db.GuestHostExtraOrders.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.OrgId == order.OrgId && x.Id != order.Id && x.StripeIntentId == intentId).ToListAsync(ct);
        foreach (var sibling in siblings)
        {
            sibling.StripeIntentId = null;
            sibling.StripeAccountId = null;
        }
    }

    private async Task ReleaseIntentAsync(Guid orgId, PaymentIntent intent, string? account, CancellationToken ct)
    {
        var holders = await db.GuestHostExtraOrders.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.OrgId == orgId && x.StripeIntentId == intent.Id).ToListAsync(ct);
        foreach (var holder in holders)
        {
            holder.StripeIntentId = null;
            holder.StripeAccountId = null;
        }
        await db.SaveChangesAsync(ct);
        if (intent.Status != "canceled")
            await stripe.CancelPaymentIntentAsync(intent.Id, account, $"guest-host-extra-release:{intent.Id}", ct);
    }

    private static string CartKey(IReadOnlyList<GuestHostExtraOrder> orders, IReadOnlyList<string> released)
    {
        var text = string.Join('|', orders.OrderBy(x => x.Id).Select(x => $"{x.Id:N}:{x.Quantity}:{x.Amount}")) + "#" + string.Join(',', released);
        return $"guest-host-extra-cart:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..40]}";
    }

    private Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction?> LockAllAsync(IEnumerable<Guid> extraIds, CancellationToken ct) =>
        PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            extraIds.Distinct().OrderBy(x => x).Select(x => (PostgresAdvisoryLocks.Scope.GuestHostExtra, x.ToString("N"))).ToArray());
}
