namespace Casazen.Core.Concordato.Contracts;

/// <param name="AmountCents">The unit amount of the Stripe price, in the smallest unit of <paramref name="Currency"/>.</param>
/// <param name="Currency">ISO code in lower case, as Stripe writes it.</param>
/// <param name="TaxBehavior">Stripe's <c>tax_behavior</c> of the price (<c>inclusive</c>, <c>exclusive</c> or <c>unspecified</c>), or <c>null</c>.</param>
public sealed record ConcordatoFacileOfferPrice(long AmountCents, string Currency, string? TaxBehavior);

public interface IConcordatoFacileOfferPrice
{
    /// <summary>
    /// The price of the guided contract as the Stripe price of <c>ConcordatoFacile:StripePriceId</c> charges it. <c>null</c> when no price
    /// is configured, Stripe cannot be reached or does not know it, or the price cannot be sold by the checkout (inactive, not one-time, no
    /// fixed amount): the client then shows the price as still to be confirmed, never an amount of its own.
    /// </summary>
    Task<ConcordatoFacileOfferPrice?> GetAsync(CancellationToken cancellationToken = default);
}
