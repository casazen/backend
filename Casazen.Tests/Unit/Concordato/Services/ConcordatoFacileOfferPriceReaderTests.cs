using System.Net;
using Casazen.Core.Options;
using Casazen.Infrastructure.Concordato.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Concordato.Services;

public class ConcordatoFacileOfferPriceReaderTests
{
    private const string PriceId = "price_test_guided_contract";

    private readonly Mock<Stripe.IStripeClient> _client = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private int _calls;

    public ConcordatoFacileOfferPriceReaderTests()
    {
        _client.SetupGet(c => c.ApiBase).Returns("https://api.stripe.com");
    }

    [Fact]
    public async Task GetAsync_SellableOneTimePrice_ReturnsItsAmountCurrencyAndTaxBehavior()
    {
        StripeReturns(SellablePrice());

        var price = await Reader().GetAsync();

        Assert.NotNull(price);
        Assert.Equal(4_200, price.AmountCents);
        Assert.Equal("eur", price.Currency);
        Assert.Equal("inclusive", price.TaxBehavior);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GetAsync_NoConfiguredPrice_ReturnsNullWithoutCallingStripe(string? priceId)
    {
        StripeReturns(SellablePrice());

        var price = await Reader(priceId).GetAsync();

        Assert.Null(price);
        Assert.Equal(0, _calls);
    }

    [Fact]
    public async Task GetAsync_PriceUnknownToStripe_ReturnsNull()
    {
        _client
            .Setup(c => c.RequestAsync<Stripe.Price>(
                It.IsAny<HttpMethod>(), It.IsAny<string>(), It.IsAny<Stripe.BaseOptions>(), It.IsAny<Stripe.RequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Stripe.StripeException(
                HttpStatusCode.NotFound,
                new Stripe.StripeError { Type = "invalid_request_error", Code = "resource_missing" },
                "No such price"));

        Assert.Null(await Reader().GetAsync());
    }

    public static TheoryData<string> UnsellablePrices => ["inactive", "recurring", "tiered", "customAmount", "noAmount", "otherId"];

    [Theory]
    [MemberData(nameof(UnsellablePrices))]
    public async Task GetAsync_PriceTheCheckoutCannotSell_ReturnsNull(string variant)
    {
        var price = SellablePrice();
        switch (variant)
        {
            case "inactive": price.Active = false; break;
            case "recurring":
                price.Type = "recurring";
                price.Recurring = new Stripe.PriceRecurring { Interval = "month", IntervalCount = 1 };
                break;
            case "tiered": price.BillingScheme = "tiered"; break;
            case "customAmount": price.CustomUnitAmount = new Stripe.PriceCustomUnitAmount(); break;
            case "noAmount": price.UnitAmount = null; break;
            case "otherId": price.Id = "price_other"; break;
        }
        StripeReturns(price);

        Assert.Null(await Reader().GetAsync());
    }

    [Fact]
    public async Task GetAsync_CalledAgain_ReadsStripeOnce()
    {
        StripeReturns(SellablePrice());
        var reader = Reader();

        await reader.GetAsync();
        var second = await reader.GetAsync();

        Assert.Equal(4_200, second!.AmountCents);
        Assert.Equal(1, _calls);
    }

    private ConcordatoFacileOfferPriceReader Reader(string? priceId = PriceId) => new(
        Options.Create(new ConcordatoFacileOptions { StripePriceId = priceId }),
        _cache,
        NullLogger<ConcordatoFacileOfferPriceReader>.Instance,
        _client.Object);

    private void StripeReturns(Stripe.Price price) =>
        _client
            .Setup(c => c.RequestAsync<Stripe.Price>(
                HttpMethod.Get, $"/v1/prices/{PriceId}", It.IsAny<Stripe.BaseOptions>(), It.IsAny<Stripe.RequestOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                _calls++;
                return Task.FromResult(price);
            });

    private static Stripe.Price SellablePrice() => new()
    {
        Id = PriceId,
        Active = true,
        Type = "one_time",
        BillingScheme = "per_unit",
        Currency = "eur",
        UnitAmount = 4_200,
        TaxBehavior = "inclusive",
    };
}
