using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Suppliers;
using System.Text.Json;
using SubscriptionStatus = Casazen.Core.Entities.Enums.SubscriptionStatus;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Stripe;
using Session = Stripe.Checkout.Session;
using SessionService = Stripe.Checkout.SessionService;

namespace Casazen.Infrastructure.Services;

public sealed partial class WorkspaceSdiBillingService
{
    // Called only inside StripeWebhookHandler's signed platform event transaction.
    // Always re-read the session after taking the checkout lock so an older event cannot undo a renewal.
    internal async Task HandleCheckoutAsync(Session input, bool failed, CancellationToken ct)
    {
        if (!Guid.TryParse(input.Metadata?.GetValueOrDefault("orgId"), out var orgId) || input.Livemode == access.Sandbox)
            return;
        await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.OrgBillingCheckout, orgId.ToString("N")));
        var order = await Orders.SingleOrDefaultAsync(p => p.OrgId == orgId && p.SessionId == input.Id && p.Sandbox == access.Sandbox, ct);
        if (order == null || !Matches(order, input.Metadata) || input.CustomerId != order.CustomerId) return;
        await RefreshAsync(order, null, failed, ct);
    }

    // Subscription and invoice events come through the base-plan handler, already holding this org's lock.
    // Consume marked events even on a mismatch. A standalone subscription can never drive a host plan.
    internal async Task<bool> HandleSubscriptionAsync(Guid orgId, Subscription input, CancellationToken ct)
    {
        var marked = input.Metadata?.ContainsKey(OrderKey) == true;
        Guid.TryParse(input.Metadata?.GetValueOrDefault(OrderKey), out var orderId);
        var order = await Orders.SingleOrDefaultAsync(p => p.OrgId == orgId && p.Kind == Monthly &&
            (p.SubscriptionId == input.Id || p.SubscriptionId == null && p.Id == orderId), ct);
        if (order == null) return marked;
        if (order.Sandbox == access.Sandbox && input.Livemode != order.Sandbox && input.CustomerId == order.CustomerId)
            await RefreshAsync(order, input.Id, false, ct);
        return true;
    }

    internal async Task HandleRefundAsync(Charge charge, CancellationToken ct)
    {
        if (!Guid.TryParse(charge.Metadata?.GetValueOrDefault("orgId"), out var orgId) ||
            !Guid.TryParse(charge.Metadata?.GetValueOrDefault(OrderKey), out var id) ||
            charge.Livemode == access.Sandbox || charge.AmountRefunded <= 0) return;
        await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.OrgBillingCheckout, orgId.ToString("N")));
        var order = await Orders.SingleOrDefaultAsync(p => p.OrgId == orgId && p.Id == id && p.Kind == TopUp &&
            p.Sandbox == access.Sandbox && p.CustomerId == charge.CustomerId, ct);
        if (order == null || !Matches(order, charge.Metadata)) return;
        await RefreshAsync(order, null, false, ct);
    }

    private async Task RefreshAsync(WorkspaceSdiPurchase order, string? subscriptionId, bool failed, CancellationToken ct)
    {
        if (!StripeModeMatches(order.Sandbox) ||
            !await db.Orgs.AnyAsync(o => o.Id == order.OrgId && o.StripeCustomerId == order.CustomerId, ct)) return;
        var session = await new SessionService(Client).GetAsync(order.SessionId, new Stripe.Checkout.SessionGetOptions
        {
            Expand = order.Kind == Monthly ? ["line_items", "subscription.latest_invoice"] : ["line_items", "payment_intent.latest_charge"],
        }, cancellationToken: ct);
        if (subscriptionId != null && subscriptionId != session.SubscriptionId) return;
        ApplyPayment(order, session, failed, Now);
        if (order.Kind == Monthly && order.Plan is Business or Pro)
        {
            var org = await db.Orgs.SingleAsync(o => o.Id == order.OrgId, ct);
            ApplyLegacySupplierPlan(org, order, Now);
        }
        await db.SaveChangesAsync(ct);
    }

    internal static void ApplyLegacySupplierPlan(Org org, WorkspaceSdiPurchase order, DateTime now)
    {
        if (org.OrgType != OrgType.Supplier || org.Id != order.OrgId || org.StripeCustomerId != order.CustomerId ||
            !string.IsNullOrEmpty(org.SubscriptionId) || order.Kind != Monthly || order.Plan is not (Business or Pro) ||
            order.SubscriptionId == null || order.PaidAt == null) return;
        var code = $"supplier_{order.Plan}";
        if (order.Status == "active" && order.CurrentPeriodEnd > now)
        {
            org.CommercialPaymentConfirmed = true;
            org.CommercialPaidAddonsJson = JsonSerializer.Serialize(new[] { code });
            org.SubscriptionStatus = SubscriptionStatus.Active;
        }
        else if (SupplierPlans.For(org).Code == code)
        {
            org.CommercialPaymentConfirmed = false;
            org.CommercialPaidAddonsJson = "[]";
            org.SubscriptionStatus = SubscriptionStatus.None;
        }
    }

    private static bool Matches(WorkspaceSdiPurchase order, Dictionary<string, string>? metadata) =>
        metadata != null && (order.Plan == null || order.Kind == Monthly && order.Plan is Business or Pro) &&
        metadata.GetValueOrDefault("sdiPlan") == order.Plan &&
        Metadata(order).All(pair => metadata.GetValueOrDefault(pair.Key) == pair.Value);

    internal static void ApplyPayment(WorkspaceSdiPurchase order, Session session, bool failed, DateTime now)
    {
        if (session.Id != order.SessionId || session.CustomerId != order.CustomerId || session.Livemode == order.Sandbox ||
            session.Mode != (order.Kind == Monthly ? "subscription" : "payment") || !Matches(order, session.Metadata))
            return;
        if (session.Status == "expired" && order.Status == "open")
        {
            order.Status = "expired";
            return;
        }
        if (session.Status != "complete" || session.Currency != "eur" || session.AmountSubtotal != order.UnitAmount ||
            session.LineItems is not { HasMore: false, Data: [{ Quantity: 1, Price: { } price }] } ||
            price.Id != order.PriceId || !MatchesPrice(price, order.Kind, order.UnitAmount, order.Sandbox))
            return;
        if (order.Kind == Monthly)
        {
            var subscription = session.Subscription;
            if (subscription == null || string.IsNullOrEmpty(subscription.Id) ||
                order.SubscriptionId != null && subscription.Id != order.SubscriptionId ||
                subscription.CustomerId != order.CustomerId || subscription.Livemode == order.Sandbox) return;
            order.SubscriptionId = subscription.Id;
            if (!Matches(order, subscription.Metadata) ||
                subscription.Items is not { HasMore: false, Data: [{ Quantity: 1, Price: { } current } item] } ||
                current.Id != order.PriceId || !MatchesPrice(current, Monthly, order.UnitAmount, order.Sandbox))
            {
                order.Status = subscription.Status == "canceled" ? "canceled" : "invalid";
                return;
            }
            if (subscription.Status != "active")
            {
                order.Status = subscription.Status;
                return;
            }
            if (session.PaymentStatus != "paid" || subscription.LatestInvoice is not { Status: "paid", Currency: "eur" } invoice ||
                invoice.CustomerId != order.CustomerId || invoice.Livemode == order.Sandbox ||
                invoice.Parent?.SubscriptionDetails?.SubscriptionId != subscription.Id || invoice.AmountPaid < order.UnitAmount)
            {
                order.Status = "processing";
                return;
            }
            order.CurrentPeriodEnd = item.CurrentPeriodEnd;
            order.Status = "active";
            order.PaidAt ??= now;
            return;
        }

        if (order.Kind != TopUp || order.Status == "refunded") return;
        if (session.PaymentStatus != "paid")
        {
            if (order.PaidAt == null && order.Status != "expired") order.Status = failed ? "expired" : "processing";
            return;
        }
        if (session.PaymentIntent is not { Status: "succeeded", Currency: "eur", LatestCharge: { } charge } intent ||
            string.IsNullOrWhiteSpace(intent.Id) || order.PaymentIntentId != null && order.PaymentIntentId != intent.Id ||
            !Matches(order, intent.Metadata) || intent.CustomerId != order.CustomerId || intent.Livemode == order.Sandbox ||
            intent.AmountReceived != session.AmountTotal || intent.AmountReceived < order.UnitAmount ||
            charge.PaymentIntentId != intent.Id || charge.Livemode == order.Sandbox || charge.CustomerId != order.CustomerId ||
            !charge.Paid || !charge.Captured) return;
        order.PaymentIntentId = intent.Id;
        order.PaidAt ??= now;
        order.Status = charge.AmountRefunded > 0 ? "refunded" : "paid";
    }
}
