using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Stripe;
using Xunit;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;
using SubscriptionStatus = Casazen.Core.Entities.Enums.SubscriptionStatus;

namespace Casazen.Tests.Unit.Services;

public sealed class Base31StripePricingTests
{
    private readonly IConfiguration _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Features:Base31Checkout"] = "true",
        ["Features:AiTokenCredit"] = "true",
        ["Features:Routines"] = "true",
        ["Features:FiscalDocumentIssuance"] = "true",
        ["Features:SdiSubmission"] = "true",
        ["Features:SdiQuota31"] = "true",
        ["Sdi:Provider:Name"] = "invoicetronic",
        ["Sdi:Provider:ApiKey"] = "fake",
        ["Sdi:Provider:WebhookSecret"] = new string('s', 32),
        ["Sdi:Quota:IndexKey"] = new string('k', 32),
        ["Billing:Base31:Prices:host"] = "price_host",
        ["Billing:Base31:Prices:extra-home"] = "price_extra",
        ["Billing:Base31:Prices:agency"] = "price_agency",
        ["Billing:Base31:Prices:sdi"] = "price_sdi",
        ["Billing:Base31:Prices:ai"] = "price_ai",
        ["Billing:Prices:Starter"] = "price_legacy",
        ["Billing:OwnerAddons:ai:PriceId"] = "price_old_ai",
        ["Billing:Prices:Pro"] = "price_pro",
    }).Build();

    private static readonly CommercialSignup Agency = new()
    {
        Catalog = CommercialCatalogs.Base31,
        Profile = "agency",
        AgencyName = "Example",
        PlanTier = "Agency",
        Rooms = 25,
    };

    private static OrgEntity Workspace() => new()
    {
        CommercialCatalog = CommercialCatalogs.Base31,
        PlanTier = PlanTier.Agency,
        CommercialSignupJson = Agency.Serialize(),
        SubscriptionId = "sub_31",
        StripeCustomerId = "cus_31",
        CommercialRoomAllowance = 25,
        CommercialPaymentConfirmed = true,
        SubscriptionStatus = SubscriptionStatus.Active,
    };

    private static Subscription Live(OrgEntity org) => new()
    {
        Id = org.SubscriptionId,
        CustomerId = org.StripeCustomerId,
        Status = "active",
        Metadata = new() { ["orgId"] = org.Id.ToString(), ["commercialCatalog"] = "4", ["commercialConfiguration"] = Agency.Fingerprint },
        Items = new() { Data = [new() { Price = new Price { Id = "price_agency" }, Quantity = 25 }] },
    };

    [Fact]
    public void Quote_SeparateSdi_RequiresIssuerCheckoutAndKeepsBaseAndAi()
    {
        _config["Features:SdiChannelChoice"] = "true";
        Assert.False(Base31Offer.Purchasable(_config, CommercialAddon.Sdi));
        Assert.False(Base31Offer.CanSell(_config, Agency with { Addons = ["sdi"], VatCount = 1 }));
        Assert.Throws<DomainRuleException>(() => StripeBillingService.Quote(_config, Workspace(), PlanTier.Agency,
            "success", "cancel", Agency with { Addons = ["sdi"], VatCount = 1 }));
        Assert.True(Base31Offer.CanSell(_config, Agency with { Addons = ["ai"] }));
    }

    [Fact]
    public void Pilot_OnlySelectedAgencyGetsTheZeroCheckoutAndANewSessionKey()
    {
        var org = Workspace();
        var original = StripeBillingService.Quote(_config, org, PlanTier.Agency, "success", "cancel", Agency);
        _config["Billing:Base31:Pilot:OrgId"] = org.Id.ToString();
        var pilot = StripeBillingService.Quote(_config, org, PlanTier.Agency, "success", "cancel", Agency);
        Assert.Equal(AgencyPilot.CouponId, Assert.Single(pilot.Discounts).Coupon);
        Assert.Equal("if_required", pilot.PaymentMethodCollection);
        Assert.Equal(AgencyPilot.CouponId, pilot.SubscriptionData.Metadata[AgencyPilot.Marker]);
        Assert.NotEqual(original.Metadata[StripeBillingService.QuoteKey], pilot.Metadata[StripeBillingService.QuoteKey]);
        var other = StripeBillingService.Quote(_config, Workspace(), PlanTier.Agency, "success", "cancel", Agency);
        Assert.Null(other.Discounts);
        Assert.DoesNotContain(AgencyPilot.Marker, other.Metadata.Keys);
    }

    [Fact]
    public void Quote_Agency_PricesExtrasByOrganizationAndVat()
    {
        var signup = Agency with { Addons = ["ai", "sdi"], VatCount = 3 };
        var quote = StripeBillingService.Quote(_config, Workspace(), PlanTier.Agency, "success", "cancel", signup);
        Assert.Equal(new[] { "price_agency", "price_ai", "price_sdi" }, quote.LineItems.Select(line => line.Price));
        Assert.Equal(new long?[] { 25, 1, 3 }, quote.LineItems.Select(line => line.Quantity));
        Assert.Equal(409.70m, Base31Offer.Total(signup));
        Assert.DoesNotContain(AgencyUsagePricing.MetadataKey, quote.Metadata.Keys);
        Assert.Equal("4", quote.SubscriptionData.Metadata["commercialCatalog"]);
        Assert.Equal(signup.Fingerprint, quote.SubscriptionData.Metadata["commercialConfiguration"]);
    }

    [Theory]
    [InlineData(1, 12)]
    [InlineData(10, 48)]
    public void Quote_Host_ChargesOnlyAdditionalHomesAfterFirst(int properties, int total)
    {
        var signup = new CommercialSignup { Catalog = CommercialCatalogs.Base31, Rooms = properties };
        var org = new OrgEntity { CommercialCatalog = CommercialCatalogs.Base31 };
        var quote = StripeBillingService.Quote(_config, org, PlanTier.Starter, "success", "cancel", signup);
        Assert.Equal(("price_host", 1L), (quote.LineItems[0].Price, quote.LineItems[0].Quantity));
        if (properties == 1) Assert.Single(quote.LineItems);
        else Assert.Equal(("price_extra", 9L), (quote.LineItems[1].Price, quote.LineItems[1].Quantity));
        Assert.Equal(total, Base31Offer.Total(signup));
    }

    [Theory]
    [InlineData("Features:Base31Checkout", "false")]
    [InlineData("Features:AiTokenCredit", "false")]
    [InlineData("Billing:Base31:Prices:ai", "price_agency")]
    [InlineData("Billing:Base31:PreviousPrices:sdi:0", "price_ai")]
    [InlineData("Billing:Base31:Prices:agency", "price_legacy")]
    [InlineData("Billing:Base31:Prices:agency", "")]
    public void Quote_UnavailableOrAmbiguousPrice_RefusesCheckout(string key, string value)
    {
        _config[key] = value;
        Assert.Throws<DomainRuleException>(() => StripeBillingService.Quote(_config, Workspace(), PlanTier.Agency,
            "success", "cancel", Agency with { Addons = ["ai"] }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Quote_RotatedAddonPrice_InvalidatesSessionOnly(bool base31)
    {
        var signup = (base31 ? Agency : new CommercialSignup { PlanTier = "Pro" }) with { Addons = ["ai"] };
        var org = base31 ? Workspace() : new OrgEntity { PlanTier = PlanTier.Pro };
        var original = StripeBillingService.Quote(_config, org, org.PlanTier, "success", "cancel", signup);
        _config[base31 ? "Billing:Base31:Prices:ai" : "Billing:OwnerAddons:ai:PriceId"] = "price_next";
        var next = StripeBillingService.Quote(_config, org, org.PlanTier, "success", "cancel", signup);
        Assert.NotEqual(original.Metadata[StripeBillingService.QuoteKey], next.Metadata[StripeBillingService.QuoteKey]);
        Assert.Equal(original.Metadata["commercialConfiguration"], next.Metadata["commercialConfiguration"]);
    }

    [Fact]
    public async Task StartCommercialCheckoutAsync_ExpiresOnlyStalePricesAndReusesTheCurrentQuote()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var org = Workspace();
        var signup = Agency with { Addons = ["ai"] };
        org.CommercialSignupJson = signup.Serialize();
        org.SubscriptionId = null;
        org.SubscriptionStatus = SubscriptionStatus.None;
        org.CommercialPaymentConfirmed = false;
        org.CommercialRoomAllowance = 0;
        db.Orgs.Add(org);
        await db.SaveChangesAsync();
        string Quote() => StripeBillingService.Quote(_config, org, PlanTier.Agency, "success", "cancel", signup)
            .Metadata[StripeBillingService.QuoteKey];
        var original = Quote();
        _config["Billing:Base31:Prices:ai"] = "price_new_ai";
        var stripe = new Mock<IStripeBillingService>(MockBehavior.Strict);
        stripe.Setup(s => s.ListSubscriptionsAsync("cus_31", It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<StripeSubscriptionSummary>());
        stripe.Setup(s => s.ListOpenCheckoutSessionsAsync("cus_31", It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new StripeCheckoutSession("cs_old", "old", PlanTier.Agency, original, "success"),
            new StripeCheckoutSession("cs_new", "new", PlanTier.Agency, Quote(), "success"),
        });
        stripe.Setup(s => s.ExpireCheckoutSessionAsync("cs_old", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var service = new BillingCheckoutService(db, stripe.Object, NullLogger<BillingCheckoutService>.Instance, _config);
        Assert.Equal("new", await service.StartCommercialCheckoutAsync(org.Id, org.PlanTier, "success", "cancel", signup));
        stripe.Verify(s => s.ExpireCheckoutSessionAsync("cs_old", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void MatchesTariff_RefusesIncorrectAmountPeriodAndTax()
    {
        var price = new Price
        {
            Currency = "eur",
            BillingScheme = "per_unit",
            TaxBehavior = "exclusive",
            UnitAmountDecimal = 1690m,
            Recurring = new PriceRecurring { UsageType = "licensed", Interval = "month", IntervalCount = 1 },
        };
        Assert.True(Base31StripePricing.MatchesTariff(price, "sdi"));
        Assert.False(Base31StripePricing.MatchesTariff(price, "agency"));
        price.UnitAmountDecimal = 1490m;
        Assert.False(Base31StripePricing.MatchesTariff(price, "sdi"));
        price.UnitAmountDecimal = 1690m;
        price.Recurring.Interval = "year";
        Assert.False(Base31StripePricing.MatchesTariff(price, "sdi"));
        price.Recurring.Interval = "month";
        price.TaxBehavior = "inclusive";
        Assert.False(Base31StripePricing.MatchesTariff(price, "sdi"));
    }

    [Fact]
    public void Read_RejectsWrongWorkspaceCatalogFingerprintTierAndDuplicateLines()
    {
        var org = Workspace();
        var sub = Live(org);
        Assert.NotNull(Base31StripePricing.Read(_config, org, sub));
        foreach (var key in new[] { "orgId", "commercialCatalog", "commercialConfiguration" })
        {
            sub = Live(org);
            sub.Metadata.Remove(key);
            Assert.Null(Base31StripePricing.Read(_config, org, sub));
        }
        sub = Live(org);
        sub.Items.Data[0].Price.Id = "price_host";
        Assert.Null(Base31StripePricing.Read(_config, org, sub));
        sub = Live(org);
        sub.Items.Data.Add(sub.Items.Data[0]);
        Assert.Null(Base31StripePricing.Read(_config, org, sub));
    }

    [Fact]
    public void Prepare_LegacyOwnerAddonWithPreviousId_IsNotChargedTwice()
    {
        _config["Billing:OwnerAddons:ai:PreviousPrices:0"] = "price_original_ai";
        var org = new OrgEntity { SubscriptionId = "sub_pro", StripeCustomerId = "cus_pro", PlanTier = PlanTier.Pro };
        var live = Live(org);
        live.Metadata.Clear();
        live.Items.Data =
        [
            new() { Price = new Price { Id = "price_pro" }, Quantity = 1 },
            new() { Price = new Price { Id = "price_original_ai" }, Quantity = 1 },
        ];
        Assert.Equal("already_active", CommercialAddonPurchaseService.Prepare(_config, org, "ai", live).Result!.Status);
    }

    [Fact]
    public void Prepare_PendingSdiUpdate_ReturnsPaymentOnlyForMatchingVatCount()
    {
        var org = Workspace();
        var sub = Live(org);
        sub.PendingUpdate = new SubscriptionPendingUpdate
        {
            SubscriptionItems = [new() { Price = new Price { Id = "price_sdi" }, Quantity = 2 }],
        };
        sub.LatestInvoice = new Invoice { HostedInvoiceUrl = "https://invoice.stripe.com/example" };
        var purchase = CommercialAddonPurchaseService.Prepare(_config, org, "sdi", sub, requestedQuantity: 2);
        Assert.Equal("payment_required", purchase.Result!.Status);
        Assert.Equal(sub.LatestInvoice.HostedInvoiceUrl, purchase.Result.PaymentUrl);
        var conflict = Assert.Throws<DomainConflictException>(() =>
            CommercialAddonPurchaseService.Prepare(_config, org, "sdi", sub, requestedQuantity: 3));
        Assert.Equal("commercial_update_pending", conflict.Code);
    }

    [Fact]
    public void Prepare_AfterActivation_ChargesOneAiAndOnlyRequestedVatSlots()
    {
        var org = Workspace();
        var sub = Live(org);
        var ai = CommercialAddonPurchaseService.Prepare(_config, org, "ai", sub, requestedQuantity: 1);
        Assert.Equal(("price_ai", 1L), (ai.PriceId, ai.Quantity));
        var sdi = CommercialAddonPurchaseService.Prepare(_config, org, "sdi", sub, requestedQuantity: 2);
        Assert.Equal(("price_sdi", 2L), (sdi.PriceId, sdi.Quantity));
        sub.Items.Data.Add(new() { Id = "si_sdi", Price = new Price { Id = "price_sdi" }, Quantity = 2 });
        Assert.Equal("already_active", CommercialAddonPurchaseService.Prepare(_config, org, "sdi", sub, requestedQuantity: 2).Result!.Status);
        var upgrade = CommercialAddonPurchaseService.Prepare(_config, org, "sdi", sub, requestedQuantity: 3);
        Assert.Equal(("si_sdi", 3L), (upgrade.ItemId, upgrade.Quantity));
        Assert.Throws<DomainConflictException>(() => CommercialAddonPurchaseService.Prepare(_config, org, "sdi", sub, requestedQuantity: 1));
        Assert.Throws<DomainRuleException>(() => CommercialAddonPurchaseService.Prepare(_config, org, "crm", sub, requestedQuantity: 1));
    }

    [Theory]
    [InlineData(true, 25, 30, false)]
    [InlineData(true, 25, 26, true)]
    [InlineData(true, 25, 12, false)]
    [InlineData(false, 1, 3, false)]
    [InlineData(false, 4, 2, false)]
    [InlineData(false, 2, 1, false)]
    public async Task ChangeProperties_AppliesOnlyTheCorrectLineAndWaitsForConfirmedIncreases(
        bool agency, int current, int target, bool pending)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var org = Workspace();
        var signup = agency ? Agency : new CommercialSignup { Catalog = CommercialCatalogs.Base31, Rooms = current };
        org.CommercialSignupJson = signup.Serialize();
        org.PlanTier = agency ? PlanTier.Agency : PlanTier.Starter;
        org.CommercialRoomAllowance = current;
        db.Orgs.Add(org);
        await db.SaveChangesAsync();

        Subscription Snapshot(int count)
        {
            var subscription = Live(org);
            subscription.Metadata["commercialConfiguration"] = signup.Fingerprint;
            subscription.Items.Data = [new()
            {
                Id = "si_base", Price = new Price { Id = agency ? "price_agency" : "price_host" }, Quantity = agency ? count : 1,
            }];
            if (!agency && count > 1)
                subscription.Items.Data.Add(new() { Id = "si_extra", Price = new Price { Id = "price_extra" }, Quantity = count - 1 });
            return subscription;
        }

        var live = Snapshot(current);
        var result = Snapshot(pending ? current : target);
        if (pending)
        {
            result.PendingUpdate = new SubscriptionPendingUpdate();
            result.LatestInvoice = new Invoice { HostedInvoiceUrl = "https://invoice.stripe.com/example" };
        }
        var price = agency ? "price_agency" : "price_extra";
        var amount = agency ? 14m : 4m;
        var stripe = new Mock<IStripeClient>();
        stripe.SetupGet(c => c.ApiBase).Returns("https://api.stripe.com");
        stripe.Setup(c => c.RequestAsync<Subscription>(HttpMethod.Get, "/v1/subscriptions/sub_31",
            It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(live);
        stripe.Setup(c => c.RequestAsync<Price>(HttpMethod.Get, "/v1/prices/" + price,
            It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Price
            {
                Id = price,
                Active = true,
                Currency = "eur",
                BillingScheme = "per_unit",
                TaxBehavior = "exclusive",
                UnitAmountDecimal = 100 * amount,
                Recurring = new PriceRecurring { UsageType = "licensed", Interval = "month", IntervalCount = 1 },
            });
        SubscriptionUpdateOptions? charged = null;
        stripe.Setup(c => c.RequestAsync<Subscription>(HttpMethod.Post, "/v1/subscriptions/sub_31",
            It.IsAny<BaseOptions>(), It.Is<RequestOptions>(o => !string.IsNullOrEmpty(o.IdempotencyKey)), It.IsAny<CancellationToken>()))
            .Callback<HttpMethod, string, BaseOptions, RequestOptions, CancellationToken>((_, _, options, _, _) =>
                charged = (SubscriptionUpdateOptions)options)
            .ReturnsAsync(result);
        var service = new CommercialAddonPurchaseService(db, _config, stripe.Object);
        var response = await service.ChangePropertiesAsync(org.Id, new(target, current, amount, org.PlanTier.ToString()), CancellationToken.None);
        Assert.Equal(pending ? "payment_required" : "processing", response.Status);
        Assert.Equal(pending ? result.LatestInvoice.HostedInvoiceUrl : null, response.PaymentUrl);
        Assert.NotNull(charged);
        Assert.Equal("pending_if_incomplete", charged.PaymentBehavior);
        Assert.Equal("always_invoice", charged.ProrationBehavior);
        var change = Assert.Single(charged.Items);
        Assert.Equal(agency ? "si_base" : current > 1 ? "si_extra" : null, change.Id);
        if (!agency && target == 1) Assert.True(change.Deleted);
        else Assert.Equal((price, (long)(agency ? target : target - 1)), (change.Price, change.Quantity));
        Assert.Equal(Math.Min(current, target), (await db.Orgs.AsNoTracking().SingleAsync()).CommercialRoomAllowance);
    }

    [Theory]
    [InlineData(0, 25, 14)]
    [InlineData(1, 25, 14)]
    [InlineData(3, 10, 14)]
    [InlineData(3, 25, 11)]
    public async Task ChangeProperties_RefusesStaleQuotesAndInsufficientCapacityBeforeStripe(int count, int previous, int unit)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var org = Workspace();
        db.Orgs.Add(org);
        for (var i = 0; i < 2; i++)
            db.Properties.Add(new Casazen.Core.Entities.Property { OrgId = org.Id, OwnerId = "owner" });
        await db.SaveChangesAsync();
        var stripe = new Mock<IStripeClient>(MockBehavior.Strict);
        var service = new CommercialAddonPurchaseService(db, _config, stripe.Object);
        var error = await Assert.ThrowsAsync<DomainConflictException>(() =>
            service.ChangePropertiesAsync(org.Id, new(count, previous, unit, "Agency"), CancellationToken.None));
        Assert.Equal("commercial_quote_changed", error.Code);
        stripe.VerifyNoOtherCalls();
    }
}
