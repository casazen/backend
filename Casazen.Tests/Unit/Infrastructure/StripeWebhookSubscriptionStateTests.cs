using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Repositories;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration;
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
            ["Features:OctorateConnector"] = "true",
            ["Billing:Addons:fiscal:PriceId"] = "price_base_fiscal",
            ["Billing:Addons:sdi:PriceId"] = "price_sdi",
            ["Billing:OwnerAddons:fiscal:PriceId"] = "price_fiscal",
            ["Features:Routines"] = "true",
            ["Features:FiscalDocumentIssuance"] = "true",
        })
        .Build();

    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase($"stripe-subscription-state-{Guid.NewGuid()}")
        .Options);

    [Theory]
    [InlineData("customer.subscription.created", "active")]
    [InlineData("customer.subscription.updated", "past_due")]
    [InlineData("customer.subscription.deleted", "canceled")]
    public async Task StandaloneSdiEventsNeverBecomeTheWorkspaceSubscription(string type, string status)
    {
        var org = await SeedOrgAsync(SubscriptionStatus.None, PlanTier.Starter, subscriptionId: null);
        var payment = Subscription(type, "sub_sdi", status, org, "price_sdi");
        var snapshot = Assert.IsType<Stripe.Subscription>(payment.Data.Object);
        snapshot.Metadata[WorkspaceSdiBillingService.OrderKey] = Guid.NewGuid().ToString("N");

        await HandleAsync(payment);

        var stored = await ReloadAsync(org.Id);
        Assert.Null(stored.SubscriptionId);
        Assert.Equal(SubscriptionStatus.None, stored.SubscriptionStatus);
        Assert.False(stored.CommercialPaymentConfirmed);
    }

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
    public async Task CommercialSignup_GrantsPlanDefaultsAndAppliedItemsAfterConfirmation()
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
        Assert.Equal(new[] { "ai", "fiscal" }, System.Text.Json.JsonSerializer.Deserialize<string[]>(paid.CommercialPaidAddonsJson!));
        Assert.Equal(new[] { "direct-booking", "compliance", "ai", "operations", "fiscal" }, CommercialEntitlements.Resolve(paid, Config).Modules);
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
        Assert.Contains("channels", CommercialEntitlements.Resolve(paid, Config).Modules);
        Assert.Contains("sdi", CommercialEntitlements.Resolve(paid, Config).Modules);
        Assert.Equal(new[] { "ai-agents", "fiscal" }, System.Text.Json.JsonSerializer.Deserialize<string[]>(paid.CommercialPaidAddonsJson!));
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

    [Fact]
    public async Task LateEventAfterRemoval_UsesAppliedItemsAndRevokesLegacyWorkspaceAddon()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Active, PlanTier.Pro, "sub_legacy");
        var previous = Subscription("customer.subscription.updated", "sub_legacy", "active", org, ProPrice);
        var previousState = (Stripe.Subscription)previous.Data.Object;
        previousState.Items.Data.Add(new() { Price = new() { Id = "price_ai" }, Quantity = 1 });
        await HandleAsync(previous);
        Assert.Contains("ai", CommercialEntitlements.Resolve(await ReloadAsync(org.Id), Config).Modules);

        var latest = (Stripe.Subscription)Subscription("customer.subscription.updated", "sub_legacy", "active", org, ProPrice).Data.Object;
        var reader = new Mock<IStripeSubscriptionSnapshotReader>();
        reader.Setup(r => r.GetSubscriptionAsync("sub_legacy", It.IsAny<CancellationToken>())).ReturnsAsync(latest);
        previous.Id = StripeTestEvents.NewEventId();
        await HandleAsync(previous, snapshots: reader.Object);
        var access = CommercialEntitlements.Resolve(await ReloadAsync(org.Id), Config);
        Assert.True(access.Active);
        Assert.DoesNotContain("ai", access.Modules);
    }

    [Fact]
    public async Task PaidInvoiceDeliveredLate_CannotRestoreAnUnpaidSubscription()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.PastDue, PlanTier.Pro, "sub_existing", DateTime.UtcNow.AddDays(-8));
        var current = (Stripe.Subscription)Subscription("customer.subscription.updated", "sub_existing", "unpaid", org, ProPrice).Data.Object;
        var reader = new Mock<IStripeSubscriptionSnapshotReader>();
        reader.Setup(r => r.GetSubscriptionAsync("sub_existing", It.IsAny<CancellationToken>())).ReturnsAsync(current);

        await HandleAsync(Invoice("invoice.paid", "sub_existing", org, "subscription_cycle"), snapshots: reader.Object);

        var stored = await ReloadAsync(org.Id);
        Assert.Equal(SubscriptionStatus.Unpaid, stored.SubscriptionStatus);
        Assert.False(CommercialEntitlements.Resolve(stored, Config).Active);
    }

    [Fact]
    public async Task PastDueSnapshotRevokesRemovedItemsAndWithholdsNewOnes()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Active, PlanTier.Pro, "sub_existing");
        var purchase = Subscription("customer.subscription.updated", "sub_existing", "active", org, ProPrice);
        ((Stripe.Subscription)purchase.Data.Object).Items.Data.Add(new() { Price = new() { Id = "price_ai" }, Quantity = 1 });
        await HandleAsync(purchase);
        var pastDue = Subscription("customer.subscription.updated", "sub_existing", "past_due", org, ProPrice);
        ((Stripe.Subscription)pastDue.Data.Object).Items.Data.Add(new() { Price = new() { Id = "price_fiscal" }, Quantity = 1 });

        await HandleAsync(pastDue);

        var access = CommercialEntitlements.Resolve(await ReloadAsync(org.Id), Config);
        Assert.True(access.Active);
        Assert.DoesNotContain("ai", access.Modules);
        Assert.DoesNotContain("fiscal", access.Modules);
    }

    [Fact]
    public async Task UnrecognizedBasePrice_RevokesPreviouslyPaidWorkspaceEvenWithoutRegistrationDraft()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Active, PlanTier.Pro, "sub_legacy");
        await HandleAsync(Subscription("customer.subscription.updated", "sub_legacy", "active", org, "price_unknown"));
        var access = CommercialEntitlements.Resolve(await ReloadAsync(org.Id), Config);
        Assert.False(access.Active);
        Assert.Empty(access.Modules);
    }

    [Theory]
    [InlineData("active", "fiscal-only:price_base_fiscal", true)]
    [InlineData("incomplete", "fiscal-only:price_base_fiscal", false)]
    [InlineData("active", "unrelated", false)]
    public async Task SupplierFiscal_RequiresConfirmedMatchingCheckout(string status, string key, bool expected)
    {
        var org = await SeedOrgAsync(SubscriptionStatus.None, PlanTier.Starter, null);
        var tracked = await _db.Orgs.FindAsync(org.Id);
        tracked!.OrgType = OrgType.Supplier;
        await _db.SaveChangesAsync();
        var evt = Subscription("customer.subscription.created", "sub_fiscal", status, org, "price_base_fiscal");
        var subscription = (Stripe.Subscription)evt.Data.Object;
        subscription.Metadata["commercialConfiguration"] = key;
        subscription.Items.Data[0].Quantity = 1;
        await HandleAsync(evt);
        var updated = await ReloadAsync(org.Id);
        Assert.Equal(expected, FiscalAddonService.Active(updated, Config));
        Assert.Equal(PlanTier.Starter, updated.PlanTier);
        if (!expected) return;
        await HandleAsync(Subscription("customer.subscription.deleted", "sub_fiscal", "canceled", org, "price_base_fiscal"));
        Assert.False(FiscalAddonService.Active(await ReloadAsync(org.Id), Config));
    }

    [Fact]
    public async Task ExistingHostFiscal_RequiresTheAdditionalLineAndLosesAccessWhenRemoved()
    {
        var org = await SeedOrgAsync(SubscriptionStatus.Active, PlanTier.Pro, "sub_host");
        var evt = Subscription("customer.subscription.updated", "sub_host", "active", org, ProPrice);
        ((Stripe.Subscription)evt.Data.Object).Items.Data.Add(new SubscriptionItem { Price = new Price { Id = "price_fiscal" }, Quantity = 1 });
        await HandleAsync(evt);
        Assert.False(FiscalAddonService.Active(await ReloadAsync(org.Id), Config));
        evt = Subscription("customer.subscription.updated", "sub_host", "active", org, ProPrice);
        ((Stripe.Subscription)evt.Data.Object).Items.Data.Add(new SubscriptionItem { Price = new Price { Id = "price_fiscal" }, Quantity = 1 });
        ((Stripe.Subscription)evt.Data.Object).Items.Data.Add(new SubscriptionItem { Price = new Price { Id = "price_sdi" }, Quantity = 1 });
        await HandleAsync(evt);
        Assert.True(FiscalAddonService.Active(await ReloadAsync(org.Id), Config));
        await HandleAsync(Subscription("customer.subscription.updated", "sub_host", "active", org, ProPrice));
        Assert.False(FiscalAddonService.Active(await ReloadAsync(org.Id), Config));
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

    private async Task HandleAsync(Event stripeEvent, IOrgAiCredit? aiCredit = null, IStripeSubscriptionSnapshotReader? snapshots = null)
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
            aiCredit: aiCredit, subscriptionSnapshots: snapshots);
        await handler.HandleEventAsync(stripeEvent, WebhookSource.Platform);
        _db.ChangeTracker.Clear();
    }

    private static Event Subscription(string type, string subscriptionId, string status, OrgEntity org, string priceId) =>
        StripeTestEvents.Subscription(type, subscriptionId, status, org.Id, org.StripeCustomerId!, priceId);

    private static Event Invoice(string type, string subscriptionId, OrgEntity org, string billingReason) =>
        StripeTestEvents.Invoice(type, subscriptionId, org.StripeCustomerId!, billingReason);
}
