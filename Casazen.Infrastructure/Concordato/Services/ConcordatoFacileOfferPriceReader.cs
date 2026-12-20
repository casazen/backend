using Casazen.Core.Concordato.Contracts;
using Casazen.Core.Options;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StripeConfiguration = Stripe.StripeConfiguration;

namespace Casazen.Infrastructure.Concordato.Services;

public sealed class ConcordatoFacileOfferPriceReader(
    IOptions<ConcordatoFacileOptions> options,
    IMemoryCache cache,
    ILogger<ConcordatoFacileOfferPriceReader> logger,
    Stripe.IStripeClient? stripeClient = null) : IConcordatoFacileOfferPrice
{
    // The access endpoint is polled while a payment is confirmed: Stripe is asked at most once per price in this window.
    internal static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);

    internal static readonly TimeSpan MissCacheLifetime = TimeSpan.FromMinutes(1);

    public async Task<ConcordatoFacileOfferPrice?> GetAsync(CancellationToken cancellationToken = default)
    {
        var priceId = options.Value.StripePriceId?.Trim();
        if (string.IsNullOrEmpty(priceId))
            return null;

        var key = $"concordatofacile-offer-price:{priceId}";
        if (cache.TryGetValue(key, out ConcordatoFacileOfferPrice? cached))
            return cached;

        var price = await ReadAsync(priceId, cancellationToken);
        cache.Set(key, price, price is null ? MissCacheLifetime : CacheLifetime);
        return price;
    }

    private async Task<ConcordatoFacileOfferPrice?> ReadAsync(string priceId, CancellationToken cancellationToken)
    {
        var client = stripeClient ?? ConfiguredClient();
        if (client is null)
            return null;

        Stripe.Price price;
        try
        {
            price = await new Stripe.PriceService(client).GetAsync(priceId, cancellationToken: cancellationToken);
        }
        catch (Stripe.StripeException ex)
        {
            logger.LogWarning(ex, "The Stripe price {PriceId} of the guided contract could not be read", priceId);
            return null;
        }

        if (!IsSellable(price, priceId))
        {
            logger.LogWarning("The Stripe price {PriceId} of the guided contract cannot be sold by the one-time checkout", priceId);
            return null;
        }

        return new ConcordatoFacileOfferPrice(price.UnitAmount!.Value, price.Currency, price.TaxBehavior);
    }

    internal static bool IsSellable(Stripe.Price price, string priceId) =>
        price is { Active: true, Type: "one_time", BillingScheme: "per_unit", CustomUnitAmount: null, TransformQuantity: null, Recurring: null }
        && price.Id == priceId
        && price.UnitAmount is > 0
        && !string.IsNullOrWhiteSpace(price.Currency);

    private Stripe.IStripeClient? ConfiguredClient()
    {
        if (string.IsNullOrWhiteSpace(StripeConfiguration.ApiKey))
        {
            var apiKey = options.Value.StripeApiKey ?? Environment.GetEnvironmentVariable("STRIPE_SECRET_KEY");
            if (string.IsNullOrWhiteSpace(apiKey))
                return null;
            StripeConfiguration.ApiKey = apiKey;
        }

        return StripeConfiguration.StripeClient;
    }
}
