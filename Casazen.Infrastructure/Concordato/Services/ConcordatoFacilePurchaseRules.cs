using System.Linq.Expressions;
using Casazen.Core.Concordato.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// When a ConcordatoFacile purchase is over (CF-BE, closes CF-IMPORT-FU1 and CF-FIX-FU2). A purchase is <c>Pending</c> from the moment
/// the Stripe Checkout Session is created; the session is created with an explicit expiry, so a purchase still <c>Pending</c> after
/// that expiry and a margin can no longer be paid through that session: it is closed. A closed purchase (<c>Failed</c>, or a
/// <c>Pending</c> that old) is not "already purchased", is not reused, and does not keep a draft from being deleted. The states are the
/// existing ones: <c>Failed</c> is documented as "payment failed or checkout session expired", so no migration is needed.
/// </summary>
public static class ConcordatoFacilePurchaseRules
{
    public static readonly TimeSpan CheckoutSessionLifetime = TimeSpan.FromHours(2);

    public static readonly TimeSpan ClosingMargin = TimeSpan.FromMinutes(10);

    public static DateTime PendingClosedBefore(DateTime utcNow) => utcNow - (CheckoutSessionLifetime + ClosingMargin);

    public static Expression<Func<ConcordatoFacilePurchase, bool>> IsOpen(DateTime utcNow)
    {
        var closedBefore = PendingClosedBefore(utcNow);
        return purchase => purchase.Status != ConcordatoFacilePurchaseStatus.Failed
            && !(purchase.Status == ConcordatoFacilePurchaseStatus.Pending && purchase.CreatedAt < closedBefore);
    }

    // The amount comes from what Stripe charges for the configured price, never from a constant: the price can change on Stripe. A value
    // Stripe does not give leaves the one already recorded, so the confirmation fills what the creation could not.
    public static void RecordCharge(ConcordatoFacilePurchase purchase, long? amountCents, string? currency)
    {
        if (amountCents is { } amount and >= 0 and <= int.MaxValue)
            purchase.AmountCents = (int)amount;
        if (!string.IsNullOrWhiteSpace(currency))
            purchase.Currency = currency.Trim().ToLowerInvariant();
    }

    // The amount recorded at checkout is what Stripe was asked to charge for this purchase, so a price changed on Stripe afterwards does
    // not reject the payment of an open session. The current Stripe price is only the fallback of a purchase that recorded nothing.
    public static async Task<ConcordatoFacileExpectedCharge?> ExpectedChargeAsync(
        ConcordatoFacilePurchase purchase,
        IConcordatoFacileOfferPrice? offerPrice,
        CancellationToken cancellationToken = default)
    {
        if (purchase.AmountCents > 0 && !string.IsNullOrWhiteSpace(purchase.Currency))
            return new ConcordatoFacileExpectedCharge(purchase.AmountCents, purchase.Currency);
        if (offerPrice is null)
            return null;
        var price = await offerPrice.GetAsync(cancellationToken);
        return price is null ? null : new ConcordatoFacileExpectedCharge(price.AmountCents, price.Currency);
    }

    public static bool Matches(ConcordatoFacileExpectedCharge? expected, long? amountCents, string? currency) =>
        expected is not null
        && amountCents == expected.AmountCents
        && !string.IsNullOrWhiteSpace(currency)
        && string.Equals(currency.Trim(), expected.Currency.Trim(), StringComparison.OrdinalIgnoreCase);
}

public sealed record ConcordatoFacileExpectedCharge(long AmountCents, string Currency);
