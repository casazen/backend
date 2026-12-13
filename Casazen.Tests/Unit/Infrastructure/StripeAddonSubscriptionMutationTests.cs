using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Moq;
using Stripe;
using Xunit;

namespace Casazen.Tests.Unit.Infrastructure;

public class StripeAddonSubscriptionMutationTests
{
    private readonly Mock<IStripeClient> client = new(MockBehavior.Strict);
    private readonly List<(HttpMethod Method, string Path, BaseOptions? Options, RequestOptions? Request)> calls = [];

    private Subscription subscription = new()
    {
        Id = "sub_fake",
        CustomerId = "cus_fake",
        Status = "active",
        Metadata = new Dictionary<string, string> { ["commercialConfiguration"] = "previous" },
        Items = new StripeList<SubscriptionItem>
        {
            Data =
            [
                new SubscriptionItem { Id = "si_other", Price = new Price { Id = "price_other" }, Quantity = 4 },
                new SubscriptionItem { Id = "si_base", Price = new Price { Id = "price_channels" }, Quantity = 2 },
            ],
            HasMore = false,
        },
    };

    public StripeAddonSubscriptionMutationTests()
    {
        client.SetupGet(c => c.ApiBase).Returns("https://api.stripe.com");
        client.Setup(c => c.RequestAsync<Subscription>(It.IsAny<HttpMethod>(), It.IsAny<string>(),
                It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>()))
            .Callback<HttpMethod, string, BaseOptions, RequestOptions, CancellationToken>((m, p, o, r, _) => calls.Add((m, p, o, r)))
            .ReturnsAsync(() => subscription);
    }

    private StripeBillingService Service() => new(new ConfigurationBuilder().Build(), client.Object);

    [Fact]
    public async Task Update_SendsBothPricesAndMetadataInExactlyOnePost()
    {
        var service = Service();
        var before = await service.ReadAddonSubscriptionAsync(subscription.Id, default);
        var date = new DateTime(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc);
        await service.UpdateAddonSubscriptionAsync(subscription.Id, before,
            new Dictionary<string, long> { ["price_channels"] = 1, ["price_channels_property"] = 3 },
            "selected", "purchase", "addon:purchase:apply", date, default);

        var write = Assert.Single(calls.Where(c => c.Method == HttpMethod.Post));
        Assert.Equal("/v1/subscriptions/sub_fake", write.Path);
        Assert.Equal("addon:purchase:apply", write.Request?.IdempotencyKey);
        var options = Assert.IsType<SubscriptionUpdateOptions>(write.Options);
        Assert.Equal("selected", options.Metadata["commercialConfiguration"]);
        Assert.Equal("purchase", options.Metadata["casazenAddonPurchase"]);
        Assert.Equal("create_prorations", options.ProrationBehavior);
        Assert.Equal("error_if_incomplete", options.PaymentBehavior);
        Assert.Equal(date, options.ProrationDate);
        Assert.Equal(2, options.Items.Count);
        Assert.Contains(options.Items, item => item.Id == "si_base" && item.Quantity == 1);
        Assert.Contains(options.Items, item => item.Price == "price_channels_property" && item.Quantity == 3);
        Assert.DoesNotContain(options.Items, item => item.Id == "si_other");
    }

    [Fact]
    public async Task Compensation_DeletesOnlyTheNewItemAndRestoresPriorQuantity()
    {
        subscription.Items.Data.Add(new SubscriptionItem { Id = "si_property", Price = new Price { Id = "price_channels_property" }, Quantity = 3 });
        var service = Service();
        var current = await service.ReadAddonSubscriptionAsync(subscription.Id, default);
        await service.UpdateAddonSubscriptionAsync(subscription.Id, current,
            new Dictionary<string, long> { ["price_channels"] = 1, ["price_channels_property"] = 0 },
            "original", null, "addon:purchase:compensate", DateTime.UtcNow, default);

        var write = Assert.Single(calls.Where(c => c.Method == HttpMethod.Post));
        var options = Assert.IsType<SubscriptionUpdateOptions>(write.Options);
        Assert.Contains(options.Items, item => item.Id == "si_property" && item.Deleted == true);
        Assert.Contains(options.Items, item => item.Id == "si_base" && item.Quantity == 1);
        Assert.DoesNotContain(options.Items, item => item.Id == "si_other");
        Assert.Equal(string.Empty, options.Metadata["casazenAddonPurchase"]);
    }

    [Fact]
    public async Task Update_WhenPortalChangedSubscription_DoesNotSendPost()
    {
        var service = Service();
        var before = await service.ReadAddonSubscriptionAsync(subscription.Id, default);
        subscription.Items.Data[0].Quantity = 5;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateAddonSubscriptionAsync(subscription.Id, before,
            new Dictionary<string, long> { ["price_channels"] = 1 }, "selected", "purchase",
            "addon:purchase:apply", DateTime.UtcNow, default));
        Assert.DoesNotContain(calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Update_WhenSnapshotIsTruncated_FailsClosed()
    {
        subscription.Items.HasMore = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().ReadAddonSubscriptionAsync(subscription.Id, default));
        Assert.DoesNotContain(calls, c => c.Method == HttpMethod.Post);
    }
}
