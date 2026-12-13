using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Repositories;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Stripe;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;
using Xunit;

namespace Casazen.Tests.Unit.Infrastructure;

public class StripeWebhookSubscriptionStateTests
{
    private const string ProPrice = "price_test_pro";
    private const string ScalePrice = "price_test_scale";

    private static readonly IConfiguration Config = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Billing:Prices:Pro"] = ProPrice,
            ["Billing:Prices:Scale"] = ScalePrice,
            ["Billing:PastDueGraceDays"] = "7",
            ["Billing:Addons:ai-agents:PriceId"] = "price_agents",
            ["Billing:Addons:ai:PriceId"] = "price_ai",
            ["Billing:Addons:channels:PriceId"] = "price_channels",
            ["Billing:Addons:channels:PerPropertyPriceId"] = "price_channels_property",
            ["Features:OctorateConnector"] = "true",
            ["Billing:OwnerAddons:fiscal:PriceId"] = "price_fiscal",
        })
        .Build();

    private AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase($"stripe-subscription-state-{Guid.NewGuid()}")
        .Options);

    [Fact]
    public async Task HandleEventAsync_IncompleteSubscriptionCreated_KeepsStarter()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.None, PlanTier.Starter, subscriptionId: null);

        await HandleAsync(Subscription("customer.subscription.created", "sub_new", "incomplete", org, ScalePrice));

        var stored = await ReloadAsync(org.Id);
        Assert.Equal(SubscriptionStatus.Incomplete, stored.SubscriptionStatus);
        Assert.Equal("sub_new", stored.SubscriptionId);
        Assert.Equal(PlanTier.Starter, stored.PlanTier);
    }

    [Fact]
    public async Task HandleEventAsync_SubscriptionBecomesActive_GrantsPriceTier()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Incomplete, PlanTier.Starter, subscriptionId: "sub_new");

        await HandleAsync(Subscription("customer.subscription.updated", "sub_new", "active", org, ScalePrice));

        var stored = await ReloadAsync(org.Id);
        Assert.Equal(SubscriptionStatus.Active, stored.SubscriptionStatus);
        Assert.Equal(PlanTier.Scale, stored.PlanTier);
    }

    [Fact]
    public async Task HandleEventAsync_CanceledSubscriptionUpdatedLate_StaysCanceled()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Canceled, PlanTier.Starter, subscriptionId: "sub_old");

        await HandleAsync(Subscription("customer.subscription.updated", "sub_old", "active", org, ScalePrice));

        var stored = await ReloadAsync(org.Id);
        Assert.Equal(SubscriptionStatus.Canceled, stored.SubscriptionStatus);
        Assert.Equal(PlanTier.Starter, stored.PlanTier);
    }

    [Fact]
    public async Task HandleEventAsync_OtherSubscriptionOfCustomerDeleted_KeepsPayingSubscription()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Active, PlanTier.Pro, subscriptionId: "sub_paying");

        await HandleAsync(Subscription("customer.subscription.deleted", "sub_duplicate", "canceled", org, ProPrice));

        var stored = await ReloadAsync(org.Id);
        Assert.Equal("sub_paying", stored.SubscriptionId);
        Assert.Equal(SubscriptionStatus.Active, stored.SubscriptionStatus);
        Assert.Equal(PlanTier.Pro, stored.PlanTier);
    }

    [Fact]
    public async Task HandleEventAsync_SecondLiveSubscription_KeepsCurrentOne()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Active, PlanTier.Pro, subscriptionId: "sub_paying");

        await HandleAsync(Subscription("customer.subscription.created", "sub_duplicate", "active", org, ScalePrice));

        var stored = await ReloadAsync(org.Id);
        Assert.Equal("sub_paying", stored.SubscriptionId);
        Assert.Equal(PlanTier.Pro, stored.PlanTier);
    }

    [Fact]
    public async Task HandleEventAsync_NewSubscriptionAfterCanceledOne_Applies()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Canceled, PlanTier.Starter, subscriptionId: "sub_old");

        await HandleAsync(Subscription("customer.subscription.created", "sub_new", "active", org, ProPrice));

        var stored = await ReloadAsync(org.Id);
        Assert.Equal("sub_new", stored.SubscriptionId);
        Assert.Equal(SubscriptionStatus.Active, stored.SubscriptionStatus);
        Assert.Equal(PlanTier.Pro, stored.PlanTier);
    }

    [Fact]
    public async Task HandleEventAsync_InvoicePaidForCanceledSubscription_DoesNotReactivate()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Canceled, PlanTier.Starter, subscriptionId: "sub_old");

        await HandleAsync(Invoice("invoice.paid", "sub_old", org, "subscription_cycle"));

        Assert.Equal(SubscriptionStatus.Canceled, (await ReloadAsync(org.Id)).SubscriptionStatus);
    }

    [Fact]
    public async Task HandleEventAsync_InvoicePaidForAnotherSubscription_KeepsCurrentStatus()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Unpaid, PlanTier.Pro, subscriptionId: "sub_current");

        await HandleAsync(Invoice("invoice.paid", "sub_other", org, "subscription_cycle"));

        var stored = await ReloadAsync(org.Id);
        Assert.Equal("sub_current", stored.SubscriptionId);
        Assert.Equal(SubscriptionStatus.Unpaid, stored.SubscriptionStatus);
    }

    [Fact]
    public async Task HandleEventAsync_InvoicePaidAfterPastDue_ReactivatesSubscription()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.PastDue, PlanTier.Pro, subscriptionId: "sub_current", pastDueSince: DateTime.UtcNow.AddDays(-2));

        await HandleAsync(Invoice("invoice.paid", "sub_current", org, "subscription_cycle"));

        var stored = await ReloadAsync(org.Id);
        Assert.Equal(SubscriptionStatus.Active, stored.SubscriptionStatus);
        Assert.Null(stored.PastDueSince);
        Assert.Equal(1, await _db.PlatformInvoices.CountAsync(i => i.OrgId == org.Id));
    }

    [Fact]
    public async Task HandleEventAsync_InvoicePaidWithoutAutomaticTax_RecordsNoVatAndManualEInvoice()
    {
        // A1-08 (d): before PL-13 the invoice recorded 22% VAT that Stripe never charged, and SDI stayed "pending".
        var org = await SeedOrgAsync(SubscriptionStatus.Active, PlanTier.Pro, subscriptionId: "sub_current");

        await HandleAsync(Invoice("invoice.paid", "sub_current", org, "subscription_cycle"));

        var invoice = await _db.PlatformInvoices.AsNoTracking().SingleAsync(i => i.OrgId == org.Id);
        Assert.Equal(0m, invoice.VatAmount);
        Assert.Equal(29.00m, invoice.TotalAmount);
        Assert.Equal(PlatformInvoiceVatTreatments.AutomaticTaxDisabled, invoice.VatTreatment);
        Assert.Equal(PlatformInvoiceTaxReviewReasons.AutomaticTaxDisabled, invoice.TaxReviewReason);
        Assert.Equal(PlatformInvoiceSdiStatuses.ManualRequired, invoice.SdiStatus);
    }

    [Fact]
    public async Task HandleEventAsync_RenewalPaymentFailed_StartsPastDueGrace()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Active, PlanTier.Pro, subscriptionId: "sub_current");

        await HandleAsync(Invoice("invoice.payment_failed", "sub_current", org, "subscription_cycle"));

        var stored = await ReloadAsync(org.Id);
        Assert.Equal(SubscriptionStatus.PastDue, stored.SubscriptionStatus);
        Assert.NotNull(stored.PastDueSince);
    }

    [Fact]
    public async Task HandleEventAsync_FirstPaymentFailed_StaysIncompleteWithoutGrace()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Incomplete, PlanTier.Starter, subscriptionId: "sub_new");

        await HandleAsync(Invoice("invoice.payment_failed", "sub_new", org, "subscription_create"));

        var stored = await ReloadAsync(org.Id);
        Assert.Equal(SubscriptionStatus.Incomplete, stored.SubscriptionStatus);
        Assert.Null(stored.PastDueSince);
    }

    [Fact]
    public async Task HandleEventAsync_PastDueOfNewSubscription_DoesNotInheritOldGraceStart()
    {
        var oldStart = DateTime.UtcNow.AddDays(-30);
        var org = await SeedOrgAsync(SubscriptionStatus.Canceled, PlanTier.Starter, subscriptionId: "sub_old", pastDueSince: oldStart);

        await HandleAsync(Subscription("customer.subscription.updated", "sub_new", "past_due", org, ProPrice));

        var stored = await ReloadAsync(org.Id);
        Assert.Equal(SubscriptionStatus.PastDue, stored.SubscriptionStatus);
        Assert.NotNull(stored.PastDueSince);
        Assert.True(stored.PastDueSince > oldStart);
    }

    [Fact]
    public async Task CommercialSignup_GrantsSelectedIncludedAndPaidModulesAfterConfirmation()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Incomplete, PlanTier.Starter, "sub_new");
        var signup = new CommercialSignup { PlanTier = "Pro", Addons = ["direct-booking", "channels", "ai", "fiscal", "crm"] };
        var trackedOrg = await _db.Orgs.FindAsync(org.Id);
        trackedOrg!.CommercialSignupJson = signup.Serialize();
        await _db.SaveChangesAsync();
        var evt = Subscription("customer.subscription.created", "sub_new", "active", org, ProPrice);
        var subscription = (Stripe.Subscription)evt.Data.Object;
        subscription.Metadata["commercialConfiguration"] = signup.Fingerprint;
        subscription.Items.Data[0].Quantity = 1;
        subscription.Items.Data.Add(new SubscriptionItem { Price = new Price { Id = "price_ai" }, Quantity = 1 });
        subscription.Items.Data.Add(new SubscriptionItem { Price = new Price { Id = "price_fiscal" }, Quantity = 1 });
        await HandleAsync(evt);
        var paid = await ReloadAsync(org.Id);
        Assert.True(paid.CommercialPaymentConfirmed);
        Assert.Equal(new[] { "direct-booking", "ai", "fiscal" }, System.Text.Json.JsonSerializer.Deserialize<string[]>(paid.CommercialPaidAddonsJson!));
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task CommercialSignup_ChannelsNeedsSelectionAndBothPrices(bool selected, bool propertyPrice, bool granted)
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Active, PlanTier.Pro, "sub_channels");
        var signup = new CommercialSignup { PlanTier = "Pro", Addons = selected ? ["channels"] : [] };
        var tracked = await _db.Orgs.FindAsync(org.Id);
        tracked!.CommercialCatalog = CommercialCatalogs.Addons2026;
        tracked.CommercialSignupJson = signup.Serialize();
        await _db.SaveChangesAsync();
        var evt = Subscription("customer.subscription.updated", "sub_channels", "active", org, ProPrice);
        var subscription = (Stripe.Subscription)evt.Data.Object;
        subscription.Metadata["commercialConfiguration"] = signup.Fingerprint;
        subscription.Items.Data[0].Quantity = 1;
        subscription.Items.Data.Add(new SubscriptionItem { Price = new Price { Id = "price_channels" }, Quantity = 1 });
        if (propertyPrice)
            subscription.Items.Data.Add(new SubscriptionItem { Price = new Price { Id = "price_channels_property" }, Quantity = 1 });
        await HandleAsync(evt);
        var stored = await ReloadAsync(org.Id);
        Assert.Equal(granted, CommercialAddon.Grants(stored, "channels"));
    }

    [PostgresFact]
    public async Task CommercialSignup_DelayedEventFromCompensatedPurchase_CannotGrantAddon()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await _db.DisposeAsync();
        await using var context = database.CreateContext();
        _db = context;
        var org = await SeedOrgAsync(SubscriptionStatus.Active, PlanTier.Pro, "sub_channels");
        var signup = new CommercialSignup { PlanTier = "Pro", Addons = ["channels"] };
        var tracked = await _db.Orgs.FindAsync(org.Id);
        tracked!.CommercialCatalog = CommercialCatalogs.Addons2026;
        tracked.CommercialSignupJson = signup.Serialize();
        tracked.CommercialPaymentConfirmed = true;
        tracked.CommercialPaidAddonsJson = "[]";
        await _db.SaveChangesAsync();

        var old = new AddonPurchaseIntent(Guid.NewGuid(), org.Id, "sub_channels", "channels",
            new StripeAddonSnapshot(signup.Fingerprint, null, "active", org.StripeCustomerId, []),
            new Dictionary<string, long> { ["price_channels"] = 1, ["price_channels_property"] = 1 },
            signup.Fingerprint, DateTime.UtcNow, true);
        await AddonPurchaseJournal.InsertAsync(_db, old, default);
        await AddonPurchaseJournal.MarkRestoredAsync(_db, old, default);

        var evt = Subscription("customer.subscription.updated", "sub_channels", "active", org, ProPrice);
        var subscription = (Stripe.Subscription)evt.Data.Object;
        subscription.Metadata["commercialConfiguration"] = signup.Fingerprint;
        subscription.Metadata["casazenAddonPurchase"] = old.Id.ToString("N");
        subscription.Items.Data[0].Quantity = 1;
        subscription.Items.Data.Add(new SubscriptionItem { Price = new Price { Id = "price_channels" }, Quantity = 1 });
        subscription.Items.Data.Add(new SubscriptionItem { Price = new Price { Id = "price_channels_property" }, Quantity = 1 });
        await HandleAsync(evt);
        await HandleAsync(evt);
        Assert.False(CommercialAddon.Grants(await ReloadAsync(org.Id), "channels"));
    }

    [Fact]
    public async Task CommercialSignup_LegacyCatalog_KeepsChannelsIncludedInPro()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Active, PlanTier.Pro, "sub_legacy");
        var signup = new CommercialSignup { PlanTier = "Pro", Addons = ["direct-booking", "channels", "ai-agents", "fiscal"] };
        var trackedOrg = await _db.Orgs.FindAsync(org.Id);
        trackedOrg!.CommercialSignupJson = signup.Serialize();
        trackedOrg.CommercialCatalog = CommercialCatalogs.Legacy;
        await _db.SaveChangesAsync();
        var evt = Subscription("customer.subscription.updated", "sub_legacy", "active", org, ProPrice);
        var subscription = (Stripe.Subscription)evt.Data.Object;
        subscription.Metadata["commercialConfiguration"] = signup.Fingerprint;
        subscription.Items.Data[0].Quantity = 1;
        subscription.Items.Data.Add(new SubscriptionItem { Price = new Price { Id = "price_agents" }, Quantity = 1 });
        subscription.Items.Data.Add(new SubscriptionItem { Price = new Price { Id = "price_fiscal" }, Quantity = 1 });
        await HandleAsync(evt);
        var paid = await ReloadAsync(org.Id);
        Assert.Equal(new[] { "channels", "direct-booking", "ai-agents", "fiscal" }, System.Text.Json.JsonSerializer.Deserialize<string[]>(paid.CommercialPaidAddonsJson!));
    }

    [Theory]
    [InlineData("paid", true)]
    [InlineData("unpaid", false)]
    public async Task AiCreditTopUp_PaidCheckout_AddsTheTokensOfTheSession(string paymentStatus, bool added)
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Active, PlanTier.Pro, "sub_topup");
        var credit = new Mock<IOrgAiCredit>();
        credit.Setup(c => c.AddTopUpAsync(org.Id, "cs_topup", 1_000_000, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var evt = new Event
        {
            Id = "evt_" + Guid.NewGuid().ToString("N"),
            Type = "checkout.session.completed",
            Data = new EventData
            {
                Object = new Stripe.Checkout.Session
                {
                    Id = "cs_topup",
                    Mode = "payment",
                    PaymentStatus = paymentStatus,
                    CustomerId = org.StripeCustomerId,
                    Metadata = new Dictionary<string, string>
                    {
                        [StripeBillingService.AiCreditTopUpMetadataKey] = org.Id.ToString(),
                        [StripeBillingService.AiCreditTopUpTokensMetadataKey] = "1000000",
                    },
                },
            },
        };
        await HandleAsync(evt, credit.Object);
        credit.Verify(c => c.AddTopUpAsync(org.Id, "cs_topup", 1_000_000, It.IsAny<CancellationToken>()), added ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task AiCreditTopUp_ForAnotherCustomer_AddsNothing()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Active, PlanTier.Pro, "sub_topup_other");
        var credit = new Mock<IOrgAiCredit>();
        var evt = new Event
        {
            Id = "evt_" + Guid.NewGuid().ToString("N"),
            Type = "checkout.session.completed",
            Data = new EventData
            {
                Object = new Stripe.Checkout.Session
                {
                    Id = "cs_foreign",
                    PaymentStatus = "paid",
                    CustomerId = "cus_someone_else",
                    Metadata = new Dictionary<string, string>
                    {
                        [StripeBillingService.AiCreditTopUpMetadataKey] = org.Id.ToString(),
                        [StripeBillingService.AiCreditTopUpTokensMetadataKey] = "1000000",
                    },
                },
            },
        };
        await HandleAsync(evt, credit.Object);
        credit.Verify(c => c.AddTopUpAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private async Task<OrgEntity> SeedOrgAsync(
        SubscriptionStatus status,
        PlanTier tier,
        string? subscriptionId,
        DateTime? pastDueSince = null)
    {
        var org = new OrgEntity
        {
            Name = "Billing Org",
            Slug = $"billing-{Guid.NewGuid():N}",
            DisplayName = "Billing Org",
            ContactEmail = "billing@example.com",
            PlanTier = tier,
            StripeCustomerId = $"cus_test_{Guid.NewGuid():N}",
            SubscriptionId = subscriptionId,
            SubscriptionStatus = status,
            PastDueSince = pastDueSince,
            IsActive = true,
        };
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return org;
    }

    private async Task<OrgEntity> ReloadAsync(Guid orgId)
    {
        _db.ChangeTracker.Clear();
        return await _db.Orgs.AsNoTracking().SingleAsync(o => o.Id == orgId);
    }

    private async Task HandleAsync(Event stripeEvent, IOrgAiCredit? aiCredit = null)
    {
        var handler = new StripeWebhookHandler(
            new PaymentRepository(_db),
            new BookingRepository(_db),
            Mock.Of<IConnectOnboardingService>(),
            _db,
            new FakeStripeBillingService(Config),
            new EntitlementService(_db, Config),
            TestPlatformInvoices.Create(_db, new FakeStripeBillingService(Config)),
            Mock.Of<IRentBillingService>(),
            Mock.Of<IPaymentRefundService>(),
            TestCheckoutPaymentSettlement.Create(_db),
            TestDeferredCharges.Create(_db),
            Mock.Of<ISupplierPaymentWebhookService>(),
            NullLogger<StripeWebhookHandler>.Instance,
            commercialConfiguration: Config,
            aiCredit: aiCredit);
        await handler.HandleEventAsync(stripeEvent, WebhookSource.Platform);
        _db.ChangeTracker.Clear();
    }

    private static Event Subscription(string type, string subscriptionId, string status, OrgEntity org, string priceId) =>
        StripeTestEvents.Subscription(type, subscriptionId, status, org.Id, org.StripeCustomerId!, priceId);

    private static Event Invoice(string type, string subscriptionId, OrgEntity org, string billingReason) =>
        StripeTestEvents.Invoice(type, subscriptionId, org.StripeCustomerId!, billingReason);
}
