using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Stripe;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;
using SubscriptionStatus = Casazen.Core.Entities.Enums.SubscriptionStatus;

namespace Casazen.Infrastructure.Services;

public sealed record Base31PropertiesQuote(int Quantity, int PreviousQuantity, decimal UnitPriceMonthly, string PlanTier);

public sealed partial class CommercialAddonPurchaseService
{
    public async Task<CommercialAddonPurchaseResult> ChangePropertiesAsync(Guid orgId, Base31PropertiesQuote quote, CancellationToken ct)
    {
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.OrgPropertySlot, orgId.ToString("N")),
            (PostgresAdvisoryLocks.Scope.OrgBillingCheckout, orgId.ToString("N")));
        var org = await db.Orgs.SingleOrDefaultAsync(o => o.Id == orgId, ct);
        if (org is null) throw SubscriptionRequired();
        await db.Entry(org).ReloadAsync(ct);
        if (org.CommercialCatalog != CommercialCatalogs.Base31 || !CommercialEntitlements.Resolve(org, configuration).Active ||
            org.SubscriptionStatus is not (SubscriptionStatus.Active or SubscriptionStatus.Trialing) ||
            string.IsNullOrEmpty(org.SubscriptionId) || string.IsNullOrEmpty(org.StripeCustomerId))
            throw SubscriptionRequired();

        var agency = org.PlanTier == PlanTier.Agency;
        var code = agency ? Base31StripePricing.Agency : Base31StripePricing.ExtraHome;
        if (!Base31Offer.Purchasable(configuration, code)) throw Unavailable();
        if (quote.PlanTier != org.PlanTier.ToString() || quote.Quantity is < 1 or > 10000 ||
            quote.PreviousQuantity != org.CommercialRoomAllowance || quote.UnitPriceMonthly != Base31Offer.Monthly(code) ||
            quote.Quantity < await BillablePropertyCountAsync(orgId, ct))
            throw QuoteChanged();

        var client = stripeClient ?? new StripeClient(configuration["Stripe:SecretKey"]);
        var sub = await StripeBillingService.ReadSubscriptionAsync(client, org.SubscriptionId,
            new SubscriptionGetOptions { Expand = ["latest_invoice"] }, ct);
        var live = Base31StripePricing.Read(configuration, org, sub);
        if (sub.Id != org.SubscriptionId || sub.Status is not ("active" or "trialing") || sub.CancelAtPeriodEnd ||
            live is null || live.Tier != org.PlanTier)
            throw SubscriptionRequired();

        var price = Base31StripePricing.PriceId(configuration, code) ?? throw Unavailable();
        var units = agency ? quote.Quantity : quote.Quantity - 1;
        if (sub.PendingUpdate is { } pending)
        {
            if (units > 0 && pending.SubscriptionItems?.Any(i => i.Price?.Id == price && i.Quantity == units) == true &&
                live.Properties != quote.Quantity)
                return PendingPayment(sub);
            throw new DomainConflictException("commercial_update_pending", "CommercialUpdatePending");
        }
        if (live.Properties == quote.Quantity)
            return new(live.Properties == org.CommercialRoomAllowance ? "already_active" : "processing");
        if (live.Properties != quote.PreviousQuantity) throw QuoteChanged();

        await Base31StripePricing.ValidateAsync(client, configuration, code, ct);
        var item = sub.Items.Data.SingleOrDefault(i => Base31StripePricing.MatchesPriceId(configuration, code, i.Price?.Id));
        if (item is not null && string.IsNullOrEmpty(item.Id)) throw SubscriptionRequired();
        var change = units == 0
            ? new SubscriptionItemOptions { Id = item!.Id, Deleted = true }
            : new SubscriptionItemOptions { Id = item?.Id, Price = price, Quantity = units };
        var key = $"properties-{sub.Id}-{sub.LatestInvoiceId}-{price}-{quote.PreviousQuantity}-{quote.Quantity}";
        var updated = await ApplyChangeAsync(new SubscriptionService(client), sub, [change], key, ct);
        if (updated.PendingUpdate is not null) return PendingPayment(updated);

        // A new property must not fill a surrendered slot between Stripe's response and the webhook.
        // Increases remain unavailable until the webhook confirms the new subscription items.
        if (quote.Quantity < org.CommercialRoomAllowance && updated.Id == sub.Id &&
            Base31StripePricing.Read(configuration, org, updated)?.Properties == quote.Quantity)
        {
            org.CommercialRoomAllowance = quote.Quantity;
            await db.SaveChangesAsync(ct);
        }
        if (tx is not null) await tx.CommitAsync(ct);
        return new("processing");
    }
}
