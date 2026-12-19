using Casazen.Infrastructure.Billing.Services;
using Microsoft.Extensions.Configuration;
using Moq;
using Stripe;

namespace Casazen.Tests;

// Answers like Stripe for the move to the current price list: the Base prices, one subscription and the design partner coupon.
internal sealed class CurrentOfferStripe
{
    private static readonly Dictionary<string, decimal> Monthly = new()
    {
        ["price_base_host"] = 12m,
        ["price_base_extra"] = 4m,
        ["price_base_agency"] = 14m,
        ["price_base_ai"] = 9m,
        ["price_base_sdi"] = 16.90m,
    };

    public Mock<IStripeClient> Client { get; } = new();
    public List<SubscriptionUpdateOptions> Updates { get; } = [];
    public Subscription Live { get; set; } = new();

    public CurrentOfferStripe()
    {
        Client.SetupGet(c => c.ApiBase).Returns("https://api.stripe.com");
        foreach (var (id, amount) in Monthly)
            Client.Setup(c => c.RequestAsync<Price>(HttpMethod.Get, "/v1/prices/" + id,
                It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Price
                {
                    Id = id,
                    Active = true,
                    Currency = "eur",
                    TaxBehavior = "exclusive",
                    BillingScheme = "per_unit",
                    UnitAmountDecimal = 100 * amount,
                    Recurring = new PriceRecurring { Interval = "month", IntervalCount = 1, UsageType = "licensed" },
                });
        Client.Setup(c => c.RequestAsync<Subscription>(HttpMethod.Get, "/v1/subscriptions/sub_org",
            It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => Live);
        Client.Setup(c => c.RequestAsync<Subscription>(HttpMethod.Post, "/v1/subscriptions/sub_org",
                It.IsAny<BaseOptions>(), It.Is<RequestOptions>(o => !string.IsNullOrEmpty(o.IdempotencyKey)), It.IsAny<CancellationToken>()))
            .Callback<HttpMethod, string, BaseOptions, RequestOptions, CancellationToken>((_, _, options, _, _) =>
                Updates.Add((SubscriptionUpdateOptions)options))
            .ReturnsAsync(() => Applied(Updates[^1]));
        Client.Setup(c => c.RequestAsync<Coupon>(HttpMethod.Get, "/v1/coupons/" + CurrentOfferTransition.DesignPartnerCoupon,
            It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Coupon
            {
                Id = CurrentOfferTransition.DesignPartnerCoupon,
                PercentOff = 30,
                Duration = "repeating",
                DurationInMonths = 36,
                Valid = true,
            });
    }

    public static IConfiguration Config(Guid? partner = null) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Billing:Base31:Prices:host"] = "price_base_host",
        ["Billing:Base31:Prices:extra-home"] = "price_base_extra",
        ["Billing:Base31:Prices:agency"] = "price_base_agency",
        ["Billing:Base31:Prices:ai"] = "price_base_ai",
        ["Billing:Base31:Prices:sdi"] = "price_base_sdi",
        ["Billing:Prices:Agency"] = "price_old_agency",
        ["Billing:Prices:Pro"] = "price_old_pro",
        ["Billing:Base31:DesignPartner:OrgIds:0"] = partner?.ToString(),
    }).Build();

    public void Subscribe(Guid orgId, string planPrice, string usage = "licensed") => Live = new Subscription
    {
        Id = "sub_org",
        CustomerId = "cus_org",
        Status = "active",
        Metadata = new Dictionary<string, string> { ["orgId"] = orgId.ToString() },
        Items = new StripeList<SubscriptionItem>
        {
            Data =
            [
                new() { Id = "si_plan", Quantity = 1, Price = new Price { Id = planPrice, Recurring = new PriceRecurring { Interval = "month", IntervalCount = 1, UsageType = usage } } },
                new() { Id = "si_crm", Quantity = 1, Price = new Price { Id = "price_old_crm", Recurring = new PriceRecurring { Interval = "month", IntervalCount = 1, UsageType = "licensed" } } },
            ],
        },
    };

    private static Subscription Applied(SubscriptionUpdateOptions options) => new()
    {
        Id = "sub_org",
        CustomerId = "cus_org",
        Status = "active",
        Metadata = options.Metadata.Where(m => m.Value != "").ToDictionary(),
        Items = new StripeList<SubscriptionItem>
        {
            Data = [.. options.Items.Where(i => i.Deleted != true).Select((i, n) => new SubscriptionItem
            {
                Id = "si_new_" + n, Price = new Price { Id = i.Price }, Quantity = i.Quantity ?? 1,
            })],
        },
    };
}
