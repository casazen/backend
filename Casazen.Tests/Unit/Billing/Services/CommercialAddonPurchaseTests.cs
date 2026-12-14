using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using Stripe;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public sealed class CommercialAddonPurchaseTests
{
    private static readonly IConfiguration Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Billing:Prices:Starter"] = "price_starter",
        ["Billing:Addons:fiscal:PriceId"] = "price_starter_fiscal",
        ["Billing:Addons:sdi:PriceId"] = "price_starter_sdi",
        ["Billing:Prices:Agency"] = "price_legacy_agency",
        ["Billing:Addons:crm:PriceId"] = "price_licensed_crm",
        ["Billing:Prices:Pro"] = "price_pro",
        ["Billing:OwnerAddons:fiscal:PriceId"] = "price_fiscal",
        ["Billing:OwnerAddons:fiscal:PriceMonthly"] = "9",
        ["Billing:OwnerAddons:channels:PriceId"] = "price_channels",
        ["Billing:OwnerAddons:channels:PriceMonthly"] = "15",
        ["Billing:OwnerAddons:channels:PerPropertyPriceId"] = "price_channels_property",
        ["Billing:OwnerAddons:channels:PricePerPropertyMonthly"] = "4",
        ["Billing:OwnerAddons:sdi:PriceId"] = "price_sdi",
        ["Features:OctorateConnector"] = "true",
        ["Features:FiscalDocumentIssuance"] = "true",
        ["Billing:AgencyUsage:Prices:base"] = "price_meter_base",
        ["Billing:AgencyUsage:Prices:crm"] = "price_meter_crm",
        ["Billing:AgencyUsage:Monthly:crm"] = "4",
        ["Features:CrmMarketing"] = "true",
    }).Build();

    private static OrgEntity Workspace(PlanTier plan = PlanTier.Pro) =>
        new() { PlanTier = plan, SubscriptionId = "sub_org", StripeCustomerId = "cus_org" };

    private static Subscription Live(string price = "price_pro") => new()
    {
        Id = "sub_org",
        CustomerId = "cus_org",
        Status = "active",
        Items = new StripeList<SubscriptionItem> { Data = [new() { Price = new Price { Id = price }, Quantity = 1 }] },
    };

    [Theory]
    [InlineData("fiscal", 9, null, false)]
    [InlineData("channels", 15, 2, false)]
    [InlineData("channels", 15, 1, true)]
    public async Task PurchaseInvoicesOnlyConfirmedItemsAndLeavesAccessToTheWebhook(
        string code, int fee, int? quotedProperties, bool quoteChanged)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var org = Workspace();
        org.SubscriptionStatus = SubscriptionStatus.Active;
        db.Orgs.Add(org);
        db.Users.Add(new Casazen.Core.Entities.User { Id = "admin", OrgId = org.Id });
        for (var index = 0; index < 3; index++)
            db.Properties.Add(new Casazen.Core.Entities.Property { OrgId = org.Id, OwnerId = "admin", IsPaused = index == 2 });
        await db.SaveChangesAsync();

        var stripe = new Mock<IStripeClient>();
        stripe.SetupGet(c => c.ApiBase).Returns("https://api.stripe.com");
        var subscription = Live();
        stripe.Setup(c => c.RequestAsync<Subscription>(HttpMethod.Get, "/v1/subscriptions/sub_org",
            It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(subscription);
        void AddPrice(string id, int monthly)
        {
            stripe.Setup(c => c.RequestAsync<Price>(HttpMethod.Get, "/v1/prices/" + id,
                It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Price
                {
                    Id = id,
                    Active = true,
                    Currency = "eur",
                    TaxBehavior = "exclusive",
                    BillingScheme = "per_unit",
                    UnitAmountDecimal = 100 * monthly,
                    Recurring = new PriceRecurring { Interval = "month", IntervalCount = 1, UsageType = "licensed" },
                });
        }
        AddPrice("price_" + code, fee);
        AddPrice("price_channels_property", 4);
        SubscriptionUpdateOptions? charged = null;
        stripe.Setup(c => c.RequestAsync<Subscription>(HttpMethod.Post, "/v1/subscriptions/sub_org",
            It.IsAny<BaseOptions>(), It.Is<RequestOptions>(o => !string.IsNullOrEmpty(o.IdempotencyKey)), It.IsAny<CancellationToken>()))
            .Callback<HttpMethod, string, BaseOptions, RequestOptions, CancellationToken>((_, _, options, _, _) =>
                charged = (SubscriptionUpdateOptions)options)
            .ReturnsAsync(subscription);

        var quote = new CommercialAddonQuote("Pro", fee, 1, false, quotedProperties.HasValue ? 4m : null, quotedProperties);
        var service = new CommercialAddonPurchaseService(db, Config, stripe.Object);
        if (quoteChanged)
        {
            var error = await Assert.ThrowsAsync<DomainConflictException>(() => service.PurchaseAsync(org.Id, "admin", code, quote, CancellationToken.None));
            Assert.Equal("commercial_quote_changed", error.Code);
            Assert.Null(charged);
        }
        else
        {
            var result = await service.PurchaseAsync(org.Id, "admin", code, quote, CancellationToken.None);
            Assert.Equal("processing", result.Status);
            Assert.NotNull(charged);
            Assert.Equal("pending_if_incomplete", charged.PaymentBehavior);
            Assert.Equal("always_invoice", charged.ProrationBehavior);
            Assert.Equal(("price_" + code, 1L), (charged.Items[0].Price, charged.Items[0].Quantity));
            Assert.Equal(quotedProperties.HasValue ? 2 : 1, charged.Items.Count);
            if (quotedProperties.HasValue)
                Assert.Equal(("price_channels_property", 2L), (charged.Items[1].Price, charged.Items[1].Quantity));
        }
        Assert.Null((await db.Orgs.AsNoTracking().SingleAsync()).CommercialPaidAddonsJson);
    }

    [Fact]
    public void SdiRequiresFiscalOnTheActualSubscription()
    {
        var org = Workspace();
        var subscription = Live();
        Assert.Equal("addon_requires_other", Assert.Throws<DomainRuleException>(() =>
            CommercialAddonPurchaseService.Prepare(Config, org, "sdi", subscription)).Code);
        subscription.Items.Data.Add(new() { Price = new Price { Id = "price_fiscal" }, Quantity = 1 });
        Assert.Equal("price_sdi", CommercialAddonPurchaseService.Prepare(Config, org, "sdi", subscription).PriceId);
    }

    [Fact]
    public void OptionalModuleAddsOneLicensedItemAndRetryDoesNotChargeAgain()
    {
        var org = Workspace();
        var live = Live();
        var purchase = CommercialAddonPurchaseService.Prepare(Config, org, "fiscal", live);
        Assert.Equal("price_fiscal", purchase.PriceId);
        Assert.Equal(1L, purchase.Quantity);
        live.Items.Data.Add(new SubscriptionItem { Price = new Price { Id = purchase.PriceId }, Quantity = 1 });
        Assert.Equal("already_active", CommercialAddonPurchaseService.Prepare(Config, org, "fiscal", live).Result!.Status);
    }

    [Fact]
    public void ExistingPendingInvoiceIsReusedAndOtherChangesWait()
    {
        var live = Live();
        live.LatestInvoice = new Invoice { HostedInvoiceUrl = "https://invoice.stripe.com/test" };
        live.PendingUpdate = new SubscriptionPendingUpdate { SubscriptionItems = [new() { Price = new Price { Id = "price_fiscal" } }] };
        var result = CommercialAddonPurchaseService.Prepare(Config, Workspace(), "fiscal", live).Result;
        Assert.Equal("payment_required", result!.Status);
        Assert.Equal(live.LatestInvoice.HostedInvoiceUrl, result.PaymentUrl);
        live.PendingUpdate.SubscriptionItems.Clear();
        var error = Assert.Throws<DomainConflictException>(() =>
            CommercialAddonPurchaseService.Prepare(Config, Workspace(), "fiscal", live));
        Assert.Equal("commercial_update_pending", error.Code);
    }

    [Theory]
    [InlineData("Scale", 9, 1, false)]
    [InlineData("Pro", 8, 1, false)]
    [InlineData("Pro", 9, 2, false)]
    [InlineData("Pro", 9, 1, true)]
    public void ChangedQuoteRequiresFreshConfirmation(string tier, int amount, int quantity, bool perUnit)
    {
        var quote = new CommercialAddonQuote(tier, amount, quantity, perUnit);
        var purchase = new CommercialAddonPurchaseService.Purchase("price_fiscal", 1);
        Assert.Equal("commercial_quote_changed", Assert.Throws<DomainConflictException>(() =>
            CommercialAddonPurchaseService.ValidateQuote(quote, PlanTier.Pro, purchase, 9m)).Code);
    }

    [Fact]
    public void IncludedModuleNeedsNoSubscriptionItem()
    {
        var purchase = CommercialAddonPurchaseService.Prepare(Config, Workspace(), "operations", Live());
        Assert.Equal("already_active", purchase.Result!.Status);
        Assert.Null(purchase.PriceId);
    }

    [Fact]
    public void MeteredAgencyUsesDedicatedPriceAndOmitsSeatQuantity()
    {
        var live = Live("price_meter_base");
        live.Metadata = new() { [AgencyUsagePricing.MetadataKey] = AgencyUsagePricing.Version };
        var purchase = CommercialAddonPurchaseService.Prepare(Config, Workspace(PlanTier.Agency), "crm", live, meteredContract: true);
        Assert.True(purchase.Metered);
        Assert.Equal("price_meter_crm", purchase.PriceId);
        Assert.Null(purchase.Quantity);
    }

    [Fact]
    public void ExistingLicensedAgencyUsesItsOwnQuantityAndGenericPrice()
    {
        var org = Workspace(PlanTier.Agency);
        org.CommercialRoomAllowance = 8;
        var live = Live("price_legacy_agency");
        live.Items.Data[0].Quantity = 8;
        var purchase = CommercialAddonPurchaseService.Prepare(Config, org, "crm", live);
        Assert.False(purchase.Metered);
        Assert.Equal(8L, purchase.Quantity);
        Assert.Equal("price_licensed_crm", purchase.PriceId);
        live.Items.Data.Add(new() { Id = "si_crm", Price = new Price { Id = "price_licensed_crm" }, Quantity = 2 });
        var topUp = CommercialAddonPurchaseService.Prepare(Config, org, "crm", live);
        Assert.Equal("si_crm", topUp.ItemId);
        Assert.Equal(8L, topUp.Quantity);
        live.Items.Data[0].Quantity = 11;
        Assert.Equal("commercial_quote_changed", Assert.Throws<DomainConflictException>(() =>
            CommercialAddonPurchaseService.Prepare(Config, org, "crm", live)).Code);
    }

    [Fact]
    public void StarterOffersOnlyFiscalAndItsSdiSupplement()
    {
        var org = Workspace(PlanTier.Starter);
        var live = Live("price_starter");
        Assert.Equal("commercial_addon_unavailable", Assert.Throws<DomainRuleException>(() =>
            CommercialAddonPurchaseService.Prepare(Config, org, "crm", live)).Code);
        Assert.Equal("price_starter_fiscal", CommercialAddonPurchaseService.Prepare(Config, org, "fiscal", live).PriceId);
        Assert.Equal("addon_requires_other", Assert.Throws<DomainRuleException>(() =>
            CommercialAddonPurchaseService.Prepare(Config, org, "sdi", live)).Code);

        live.Items.Data.Add(new() { Price = new Price { Id = "price_starter_fiscal" }, Quantity = 1 });
        Assert.Equal("price_starter_sdi", CommercialAddonPurchaseService.Prepare(Config, org, "sdi", live).PriceId);
    }

    [Theory]
    [InlineData("cus_other", "active", "price_pro")]
    [InlineData("cus_org", "past_due", "price_pro")]
    public void RefusesToChargeOtherCustomerOrInactivePlan(string customerId, string status, string price)
    {
        var live = Live(price);
        live.CustomerId = customerId;
        live.Status = status;
        var error = Assert.Throws<DomainConflictException>(() =>
            CommercialAddonPurchaseService.Prepare(Config, Workspace(), "fiscal", live));
        Assert.Equal("subscription_required", error.Code);
    }
}
